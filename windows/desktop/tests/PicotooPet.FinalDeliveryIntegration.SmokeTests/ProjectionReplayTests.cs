using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PicotooPet.Desktop.Services;
using PicotooPet.FinalVideoQa.SmokeTests;

namespace PicotooPet.FinalDeliveryIntegration.SmokeTests;

internal static class ProjectionReplayTests
{
    internal static async Task RunAsync()
    {
        using var fixture = await Fixture.CreateAsync(false, true);
        var master = (await fixture.Service.ComposeAsync(fixture.Input)).Artifact
            ?? throw new InvalidOperationException("C011_ASSERT_REPLAY_MASTER_REQUIRED");
        var input = LifecycleTests.Input(fixture, master);
        var overlay = input.MasterInput.OverlayArtifact
            ?? throw new InvalidOperationException("C011_ASSERT_REPLAY_OVERLAY_REQUIRED");
        var receipt = await LifecycleTests.Service(fixture, new QaRunner(false)).VerifyAsync(input);
        var verifier = new GoalDeliveryCandidateVerifier(Path.Combine(fixture.Root, "finals"), fixture.MasterRoot);
        var candidate = await verifier.FromMasterAsync(master, input.MasterInput.NarrationPlan,
            input.MasterInput.OverlayPlan, CancellationToken.None);
        var authority = new C011QaDeliveryAuthority(input.GoalContinuation, input.ProductionJob,
            input.ProductionPlan, input.ProductionPackage);
        Check(C011QaDeliveryAuthority.Approved(candidate, input, receipt), "FIXTURE_PASS");
        var first = new VerifiedGoalDeliveryProjection(input.GoalContinuation.GoalId,
            input.ProductionJob.ProductionJobId,
            candidate with { ApprovalReceiptDigest = receipt.Receipt.ReceiptDigest }, input, receipt, authority.Fingerprint());
        var source = input.MasterInput;
        var reusedC004 = source.C004 with { Reused = true };
        var reusedOverlay = overlay with { Reused = true };
        var reusedMaster = master with { Reused = true };
        var reusedReceipt = receipt with { Reused = true };
        Check(!source.C004.Reused && !overlay.Reused && !master.Reused && !receipt.Reused, "FRESH_FLAGS");

        var root = Path.Combine(fixture.Root, "projection-replay");
        var store = new VerifiedGoalDeliveryProjectionStore(root);
        await store.WriteAsync(first, CancellationToken.None);
        var path = Directory.GetFiles(root, "*.json").Single();
        var bytes = await File.ReadAllBytesAsync(path);
        var reopened = new VerifiedGoalDeliveryProjectionStore(root);
        await reopened.WriteAsync(first, CancellationToken.None);

        // Check each allowed path independently and a restart that reuses all four.
        var replay = first with
        {
            Receipt = reusedReceipt,
            Input = input with
            {
                MasterInput = source with { C004 = reusedC004, OverlayArtifact = reusedOverlay },
                MasterArtifact = reusedMaster
            }
        };
        foreach (var replayed in new[]
        {
            first with { Receipt = reusedReceipt },
            first with { Input = input with { MasterInput = source with { C004 = reusedC004 } } },
            first with { Input = input with { MasterInput = source with { OverlayArtifact = reusedOverlay } } },
            first with { Input = input with { MasterArtifact = reusedMaster } },
            replay
        })
        {
            await reopened.WriteAsync(replayed, CancellationToken.None);
            Check(Enumerable.SequenceEqual(bytes, await File.ReadAllBytesAsync(path)), "ORIGINAL_BYTES_CHANGED");
        }

        foreach (var changed in new[]
        {
            replay with { AuthorityFingerprint = Fixture.ShaValue("changed-authority") },
            replay with { Candidate = replay.Candidate with { FileSha256 = Fixture.ShaValue("changed-video") } },
            replay with { Receipt = reusedReceipt with { Receipt = receipt.Receipt with { VerifiedAt = receipt.Receipt.VerifiedAt.AddSeconds(1) } } },
            replay with { Input = replay.Input with { MasterInput = replay.Input.MasterInput with { OverlayArtifact = reusedOverlay with { Passthrough = true } } } }
        })
        {
            await ExpectConflictAsync(reopened, changed);
            Check(Enumerable.SequenceEqual(bytes, await File.ReadAllBytesAsync(path)), "CONFLICT_REWROTE_ORIGINAL");
        }

        // Bad JSON variants remain within the valid replay length range; never heal them by parsing/reserializing.
        var json = Encoding.UTF8.GetString(bytes);
        foreach (var altered in new[]
        {
            json.Replace("\"goal_id\":", "\"bad_key\":", StringComparison.Ordinal),
            json.Replace("\"passthrough\":false,\"reused\":false", "\"reused\":false,\"reused\":false", StringComparison.Ordinal),
            json.Replace("\"passthrough\":false,\"reused\":false", "\"passthrough\":false,\"reused\":0", StringComparison.Ordinal)
        })
        {
            Check(altered != json, "MALFORMED_FIXTURE_UNCHANGED");
            var alteredBytes = Encoding.UTF8.GetBytes(altered);
            await File.WriteAllBytesAsync(path, alteredBytes);
            await ExpectConflictAsync(reopened, replay);
            Check(Enumerable.SequenceEqual(alteredBytes, await File.ReadAllBytesAsync(path)), "BAD_RECORD_REWRITTEN");
        }
        await File.WriteAllBytesAsync(path, bytes);

        // A legacy file may also have recorded all Reused values as true.
        var legacyRoot = Path.Combine(fixture.Root, "projection-legacy");
        var legacy = new VerifiedGoalDeliveryProjectionStore(legacyRoot);
        await legacy.WriteAsync(replay, CancellationToken.None);
        var legacyPath = Directory.GetFiles(legacyRoot, "*.json").Single();
        var legacyBytes = await File.ReadAllBytesAsync(legacyPath);
        await legacy.WriteAsync(first, CancellationToken.None);
        Check(Enumerable.SequenceEqual(legacyBytes, await File.ReadAllBytesAsync(legacyPath)), "LEGACY_TRUE_REWRITTEN");

        var raceRoot = Path.Combine(fixture.Root, "projection-concurrent");
        var a = new VerifiedGoalDeliveryProjectionStore(raceRoot);
        var b = new VerifiedGoalDeliveryProjectionStore(raceRoot);
        await Task.WhenAll(Task.Run(() => a.WriteAsync(replay, CancellationToken.None)),
            Task.Run(() => b.WriteAsync(first, CancellationToken.None)));
        var winnerPath = Directory.GetFiles(raceRoot).Single(); // exactly one record, no leaked temporary file
        var winner = await File.ReadAllBytesAsync(winnerPath);
        await a.WriteAsync(first, CancellationToken.None);
        await b.WriteAsync(replay, CancellationToken.None);
        Check(Enumerable.SequenceEqual(winner, await File.ReadAllBytesAsync(winnerPath)), "RACE_WINNER_REWRITTEN");
    }

    private static async Task ExpectConflictAsync(VerifiedGoalDeliveryProjectionStore store, VerifiedGoalDeliveryProjection value)
    {
        try
        {
            await store.WriteAsync(value, CancellationToken.None);
        }
        catch (InvalidDataException e) when (e.Message == "GOAL_DELIVERY_STORE_IMMUTABLE_CONFLICT")
        {
            return;
        }
        throw new InvalidOperationException("C011_ASSERT_DIFFERENT_IMMUTABLE_PROJECTION_ACCEPTED");
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException("C011_ASSERT_PROJECTION_REPLAY_" + name);
    }
}
