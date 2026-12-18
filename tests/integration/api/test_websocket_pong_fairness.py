"""A ready control request must not wait for a ready event backlog to drain."""

import asyncio
from types import SimpleNamespace

import pytest
from fastapi import WebSocketDisconnect

from picotoopet_core.api.routes.events import events

_CURSOR = 700
_TOKEN = "fixture-only"
_NONCE = "probe-only"


class _Broker:
    def __init__(self, sequences: list[int]) -> None:
        self.queue: asyncio.Queue[dict[str, int]] = asyncio.Queue(maxsize=256)
        for sequence in sequences:
            self.queue.put_nowait({"sequence": sequence})
        self.closed = False

    def subscribe(self) -> asyncio.Queue[dict[str, int]]:
        return self.queue

    def unsubscribe(self, queue: asyncio.Queue[dict[str, int]]) -> None:
        assert queue is self.queue
        self.closed = True


class _Event:
    def __init__(self, sequence: int) -> None:
        self.sequence = sequence

    def to_envelope(self) -> dict[str, int]:
        return {"sequence": self.sequence}


class _ReadySocket:
    """Mimic ASGI sends while the transport write buffer has room."""

    def __init__(self, source: str, sequences: list[int]) -> None:
        self.headers = {"authorization": f"Bearer {_TOKEN}"}
        self.query_params = {"after_sequence": str(_CURSOR)}
        self.count = len(sequences)
        self.broker = _Broker([_CURSOR, *sequences] if source == "live" else [])
        replay = [_Event(sequence) for sequence in sequences] if source == "replay" else []

        def list_after(after_sequence: int, *, limit: int) -> list[_Event]:
            assert after_sequence == _CURSOR and limit == 2000
            return replay

        self.app = SimpleNamespace(
            state=SimpleNamespace(
                services=SimpleNamespace(
                    settings=SimpleNamespace(api_token=_TOKEN),
                    broker=self.broker,
                    outbox=SimpleNamespace(list_after=list_after),
                )
            )
        )
        self.frames: list[dict] = []
        self.event_count = 0
        self.first_event = asyncio.Event()
        self.all_events = asyncio.Event()
        self.sent_ping = False

    async def accept(self) -> None:
        pass

    async def send_json(self, frame: dict) -> None:
        self.frames.append(frame)
        if "sequence" in frame:
            self.event_count += 1
            self.first_event.set()
            if self.event_count == self.count:
                self.all_events.set()

    async def receive_json(self) -> dict[str, str]:
        if not self.sent_ping:
            self.sent_ping = True
            await self.first_event.wait()
            return {"type": "ping", "nonce": _NONCE}

        await self.all_events.wait()
        raise WebSocketDisconnect()


@pytest.mark.parametrize(("source", "count"), [("replay", 2000), ("live", 192)])
def test_ready_event_backlog_yields_to_waiting_pong(source: str, count: int) -> None:
    async def scenario() -> None:
        expected = list(range(_CURSOR + 1, _CURSOR + count + 1))
        socket = _ReadySocket(source, expected)
        await asyncio.wait_for(events(socket), timeout=3)
        assert socket.broker.closed
        assert socket.frames[0]["topic"] == "connected"
        assert [frame["sequence"] for frame in socket.frames if "sequence" in frame] == expected
        pongs = [i for i, frame in enumerate(socket.frames) if frame.get("type") == "pong"]
        assert len(pongs) == 1 and socket.frames[pongs[0]]["nonce"] == _NONCE
        assert 1 <= pongs[0] - 1 <= 32, "Pong was queued behind more than one event burst"

    asyncio.run(scenario())
