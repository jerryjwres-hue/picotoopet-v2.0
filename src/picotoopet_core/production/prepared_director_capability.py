"""Local-console reviewed producer pins. Registration alone never proves availability."""

from __future__ import annotations

import hashlib
import hmac
import json
import re
from dataclasses import dataclass
from datetime import UTC, datetime
from sqlite3 import Connection, Row
from uuid import uuid4

from picotoopet_core.db.database import Database
from picotoopet_core.security import worker_pairing

from .prepared_project_models import PRODUCER_PROFILE


def _digest(domain: str, facts: list[object]) -> str:
    payload = json.dumps(
        [domain, *facts], ensure_ascii=False, separators=(",", ":"), allow_nan=False,
    )
    return hashlib.sha256(payload.encode("utf-8")).hexdigest()


def _sha(value: str) -> bool:
    return type(value) is str and re.fullmatch(r"[0-9a-f]{64}", value, flags=re.ASCII) is not None


def _validate_capability_id(value: str) -> None:
    if type(value) is not str or re.fullmatch(
        r"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}", value, flags=re.ASCII
    ) is None:
        raise ValueError("PREPARED_DIRECTOR_CAPABILITY_ID_INVALID")


def _validate_pins(
    worker_key_id: str, executor_id: str, build_sha256: str, renderer_contract_sha256: str,
    runtime_manifest_sha256: str,
) -> None:
    if (
        type(worker_key_id) is not str
        or re.fullmatch(r"wk-[0-9a-f]{40}", worker_key_id, flags=re.ASCII) is None
        or type(executor_id) is not str
        or re.fullmatch(r"[A-Za-z0-9_.-]{1,120}", executor_id, flags=re.ASCII) is None
        or not all(_sha(digest) for digest in (
            build_sha256, renderer_contract_sha256, runtime_manifest_sha256,
        ))
    ):
        raise ValueError("PREPARED_DIRECTOR_CAPABILITY_PINS_INVALID")


def _key_snapshot(row: Row | None, worker_key_id: str, executor_id: str, operator: str) -> str:
    if (
        row is None or row["revoked_at"] is not None
        or row["key_id"] != worker_key_id or row["executor_id"] != executor_id
        or row["registered_by"] != operator
        or row["trust_model"] != worker_pairing.PairedWorkerTrust.OPERATOR_TRUSTED_PRIVATE_HOST_V1
        or not _sha(row["public_key_hex"])
        or not _sha(row["key_fingerprint"])
        or not _sha(row["operator_receipt_sha256"])
    ):
        raise ValueError("PREPARED_DIRECTOR_PAIRED_KEY_UNTRUSTED")
    public = bytes.fromhex(row["public_key_hex"])
    fingerprint = hashlib.sha256(public).hexdigest()
    if (
        public == bytes(32)
        or not hmac.compare_digest(fingerprint, row["key_fingerprint"])
        or worker_key_id != "wk-" + fingerprint[:40]
    ):
        raise ValueError("PREPARED_DIRECTOR_PAIRED_KEY_IDENTITY_INVALID")
    return _digest("picotoopet.prepared-director-paired-key/1", [
        row["key_id"], row["executor_id"], row["public_key_hex"], fingerprint,
        row["registered_by"], row["operator_receipt_sha256"],
        row["enrolled_at"], row["trust_model"],
    ])


@dataclass(frozen=True, slots=True)
class PreparedDirectorCapability:
    capability_id: str
    producer_profile: str
    worker_key_id: str
    executor_id: str
    build_sha256: str
    renderer_contract_sha256: str
    runtime_manifest_sha256: str
    worker_key_snapshot_sha256: str
    registered_by: str
    operator_receipt_sha256: str
    post_enabled: bool
    enrolled_at: datetime
    revoked_at: datetime | None
    revoked_by: str | None


def _receipt_digest(
    capability_id: str, worker_key_id: str, executor_id: str, build_sha256: str,
    renderer_contract_sha256: str, runtime_manifest_sha256: str, key_snapshot_sha256: str,
    operator: str, enrolled_at: str, *, post_enabled: bool = False,
) -> str:
    facts = [
        capability_id, PRODUCER_PROFILE, worker_key_id, executor_id, build_sha256,
        renderer_contract_sha256, runtime_manifest_sha256, key_snapshot_sha256,
        operator, enrolled_at,
    ]
    if post_enabled:
        return _digest("picotoopet.prepared-director-console-post-enrollment/1",
                       [*facts, "renderer_post_once"])
    # Historical no-post enrollment receipts keep their exact prior preimage.
    return _digest("picotoopet.prepared-director-console-enrollment/1", facts)


def _stored_utc(value: str) -> datetime:
    """Timestamps written by this registry must remain exact aware UTC ISO values."""
    if type(value) is not str:
        raise ValueError("PREPARED_DIRECTOR_CAPABILITY_TIMESTAMP_INVALID")
    try:
        parsed = datetime.fromisoformat(value)
        if parsed.tzinfo is None or parsed.astimezone(UTC).isoformat() != value:
            raise ValueError("PREPARED_DIRECTOR_CAPABILITY_TIMESTAMP_INVALID")
    except (OverflowError, ValueError) as error:
        raise ValueError("PREPARED_DIRECTOR_CAPABILITY_TIMESTAMP_INVALID") from error
    return parsed


def _record(row: Row | None) -> PreparedDirectorCapability:
    if row is None:
        raise ValueError("PREPARED_DIRECTOR_CAPABILITY_NOT_FOUND")
    _validate_capability_id(row["capability_id"])
    _validate_pins(
        row["worker_key_id"], row["executor_id"], row["build_sha256"],
        row["renderer_contract_sha256"], row["runtime_manifest_sha256"],
    )
    if type(row["post_enabled"]) is not int or row["post_enabled"] not in (0, 1):
        raise ValueError("PREPARED_DIRECTOR_CAPABILITY_POST_MODE_INVALID")
    post_enabled = row["post_enabled"] == 1
    expected = _receipt_digest(
        row["capability_id"], row["worker_key_id"], row["executor_id"], row["build_sha256"],
        row["renderer_contract_sha256"], row["runtime_manifest_sha256"],
        row["worker_key_snapshot_sha256"], row["registered_by"], row["enrolled_at"],
        post_enabled=post_enabled,
    )
    if (
        row["producer_profile"] != PRODUCER_PROFILE
        or not _sha(row["worker_key_snapshot_sha256"])
        or not hmac.compare_digest(expected, row["operator_receipt_sha256"])
        or (row["revoked_at"] is None) != (row["revoked_by"] is None)
    ):
        raise ValueError("PREPARED_DIRECTOR_CAPABILITY_RECEIPT_INVALID")
    return PreparedDirectorCapability(
        capability_id=row["capability_id"], producer_profile=row["producer_profile"],
        worker_key_id=row["worker_key_id"], executor_id=row["executor_id"],
        build_sha256=row["build_sha256"], renderer_contract_sha256=row["renderer_contract_sha256"],
        runtime_manifest_sha256=row["runtime_manifest_sha256"],
        worker_key_snapshot_sha256=row["worker_key_snapshot_sha256"],
        registered_by=row["registered_by"], operator_receipt_sha256=row["operator_receipt_sha256"],
        post_enabled=post_enabled, enrolled_at=_stored_utc(row["enrolled_at"]),
        revoked_at=_stored_utc(row["revoked_at"]) if row["revoked_at"] is not None else None,
        revoked_by=row["revoked_by"],
    )


class PreparedDirectorProducerRegistry:
    """Only local console creates/revokes registration; no HTTP or execution authority."""

    def __init__(self, database: Database) -> None:
        self.database = database

    @staticmethod
    def _check_new(
        connection: Connection, worker_key_id: str, build_sha256: str,
        renderer_contract_sha256: str,
        runtime_manifest_sha256: str,
    ) -> None:
        if connection.execute(
            "SELECT 1 FROM prepared_director_capabilities WHERE producer_profile=? AND "
            "(revoked_at IS NULL OR (worker_key_id=? AND build_sha256=? "
            "AND renderer_contract_sha256=? AND runtime_manifest_sha256=?))",
            (PRODUCER_PROFILE, worker_key_id, build_sha256,
             renderer_contract_sha256, runtime_manifest_sha256),
        ).fetchone() is not None:
            raise ValueError("PREPARED_DIRECTOR_CAPABILITY_ALREADY_REGISTERED")

    def enroll_from_local_console(
        self, *, worker_key_id: str, executor_id: str, build_sha256: str,
        renderer_contract_sha256: str, runtime_manifest_sha256: str, post_enabled: bool = False,
    ) -> PreparedDirectorCapability:
        operator = worker_pairing._require_local_console(self.database.path)
        if type(post_enabled) is not bool:
            raise ValueError("PREPARED_DIRECTOR_CAPABILITY_POST_MODE_INVALID")
        _validate_pins(
            worker_key_id, executor_id, build_sha256, renderer_contract_sha256,
            runtime_manifest_sha256,
        )
        with self.database.transaction() as connection:
            paired = connection.execute(
                "SELECT * FROM production_worker_keys WHERE key_id=?", (worker_key_id,),
            ).fetchone()
            snapshot = _key_snapshot(paired, worker_key_id, executor_id, operator)
            self._check_new(
                connection, worker_key_id, build_sha256, renderer_contract_sha256,
                runtime_manifest_sha256,
            )
        # Do not hold a database lock while waiting for the actual operator.
        print(
            f"Prepared director {executor_id}: {worker_key_id}\n"
            f"Build SHA256: {build_sha256}\nRenderer contract SHA256: {renderer_contract_sha256}\n"
            f"Runtime/model manifest SHA256: {runtime_manifest_sha256}\n"
            "This pins reviewed identities on the trusted private host; not runtime attestation."
        )
        mode = "PREPARED-DIRECTOR-POST-ONCE" if post_enabled else "PREPARED-DIRECTOR"
        if post_enabled:
            print("Permit a one-shot renderer POST only with a fresh signed current reservation.")
        confirmation = (
            f"ENROLL {mode} {worker_key_id} {build_sha256} "
            f"{renderer_contract_sha256} {runtime_manifest_sha256}"
        )
        if input(f"Type exactly [{confirmation}] to enroll: ").strip() != confirmation:
            raise ValueError("PREPARED_DIRECTOR_OPERATOR_CONFIRMATION_REQUIRED")
        if worker_pairing._require_local_console(self.database.path) != operator:
            raise ValueError("PREPARED_DIRECTOR_OPERATOR_CHANGED")
        with self.database.transaction() as connection:
            current = connection.execute(
                "SELECT * FROM production_worker_keys WHERE key_id=?", (worker_key_id,),
            ).fetchone()
            if _key_snapshot(current, worker_key_id, executor_id, operator) != snapshot:
                raise ValueError("PREPARED_DIRECTOR_PAIRED_KEY_CHANGED")
            self._check_new(
                connection, worker_key_id, build_sha256, renderer_contract_sha256,
                runtime_manifest_sha256,
            )
            capability_id = str(uuid4())
            now = datetime.now(UTC).isoformat()
            receipt = _receipt_digest(
                capability_id, worker_key_id, executor_id, build_sha256, renderer_contract_sha256,
                runtime_manifest_sha256, snapshot, operator, now, post_enabled=post_enabled,
            )
            connection.execute(
                "INSERT INTO prepared_director_capabilities "
                "(capability_id,producer_profile,worker_key_id,executor_id,build_sha256,"
                "renderer_contract_sha256,runtime_manifest_sha256,worker_key_snapshot_sha256,"
                "registered_by,operator_receipt_sha256,enrolled_at,post_enabled) "
                "VALUES (?,?,?,?,?,?,?,?,?,?,?,?)",
                (capability_id, PRODUCER_PROFILE, worker_key_id, executor_id, build_sha256,
                 renderer_contract_sha256, runtime_manifest_sha256, snapshot,
                 operator, receipt, now, int(post_enabled)),
            )
            return _record(connection.execute(
                "SELECT * FROM prepared_director_capabilities WHERE capability_id=?",
                (capability_id,),
            ).fetchone())

    def get(self, capability_id: str) -> PreparedDirectorCapability:
        """Historical registration record, not current worker or render readiness."""
        _validate_capability_id(capability_id)
        return _record(self.database.fetchone(
            "SELECT * FROM prepared_director_capabilities WHERE capability_id=?", (capability_id,),
        ))

    def require_active_locked(
        self, connection: Connection, *, capability_id: str, worker_key_id: str, executor_id: str,
        build_sha256: str, renderer_contract_sha256: str, runtime_manifest_sha256: str,
    ) -> PreparedDirectorCapability:
        """Verify only the registered pins, never a signed claim or runtime availability."""
        if connection is not self.database.connection or not connection.in_transaction:
            raise ValueError("PREPARED_DIRECTOR_CAPABILITY_TRANSACTION_REQUIRED")
        _validate_capability_id(capability_id)
        _validate_pins(
            worker_key_id, executor_id, build_sha256, renderer_contract_sha256,
            runtime_manifest_sha256,
        )
        record = _record(connection.execute(
            "SELECT * FROM prepared_director_capabilities WHERE capability_id=?", (capability_id,),
        ).fetchone())
        if (
            record.revoked_at is not None or record.worker_key_id != worker_key_id
            or record.executor_id != executor_id or record.build_sha256 != build_sha256
            or record.renderer_contract_sha256 != renderer_contract_sha256
            or record.runtime_manifest_sha256 != runtime_manifest_sha256
        ):
            raise ValueError("PREPARED_DIRECTOR_CAPABILITY_SCOPE_MISMATCH")
        current = connection.execute(
            "SELECT * FROM production_worker_keys WHERE key_id=?", (worker_key_id,),
        ).fetchone()
        if _key_snapshot(current, worker_key_id, executor_id, record.registered_by) != (
            record.worker_key_snapshot_sha256
        ):
            raise ValueError("PREPARED_DIRECTOR_PAIRED_KEY_CHANGED")
        return record

    def revoke_from_local_console(self, capability_id: str) -> None:
        operator = worker_pairing._require_local_console(self.database.path)
        previous = self.get(capability_id)
        if previous.registered_by != operator:
            raise ValueError("PREPARED_DIRECTOR_OPERATOR_CHANGED")
        if previous.revoked_at is not None:
            return
        print(f"Revoke prepared director {previous.executor_id}, capability {capability_id}.")
        confirmation = f"REVOKE PREPARED-DIRECTOR {capability_id}"
        if input(f"Type exactly [{confirmation}] to revoke: ").strip() != confirmation:
            raise ValueError("PREPARED_DIRECTOR_OPERATOR_CONFIRMATION_REQUIRED")
        if worker_pairing._require_local_console(self.database.path) != operator:
            raise ValueError("PREPARED_DIRECTOR_OPERATOR_CHANGED")
        with self.database.transaction() as connection:
            observed = _record(connection.execute(
                "SELECT * FROM prepared_director_capabilities WHERE capability_id=?",
                (capability_id,),
            ).fetchone())
            if observed != previous:
                raise ValueError("PREPARED_DIRECTOR_CAPABILITY_CHANGED")
            if connection.execute(
                "UPDATE prepared_director_capabilities SET revoked_at=?, revoked_by=? "
                "WHERE capability_id=? AND revoked_at IS NULL",
                (datetime.now(UTC).isoformat(), operator, capability_id),
            ).rowcount != 1:
                raise ValueError("PREPARED_DIRECTOR_CAPABILITY_CHANGED")
