using System.Text.Json;
using PicotooPet.Desktop.Services;

var root = Directory.CreateTempSubdirectory("pap-exit-");
try
{
    string exe = Path.Combine(root.FullName, "versions", "fixture", "Picotoo Pet AI.exe");
    string dir = Directory.CreateDirectory(Path.GetDirectoryName(exe)!).FullName;
    string pointer = Path.Combine(root.FullName, "current_version.json");
    string policy = Path.Combine(root.FullName, "maintenance-exit-policy.v1");
    string current = JsonSerializer.Serialize(new { path = dir, executable = exe, version = "fixture" });
    File.WriteAllText(pointer, current);
    Check(!MaintenanceExitPolicy.EnabledFor(exe), "missing explicit policy");
    File.WriteAllText(policy, "PICOTOOPET_MAINTENANCE_EXIT_V1=ENABLED");
    Check(MaintenanceExitPolicy.EnabledFor(exe), "explicit policy and exact active version");
    File.WriteAllText(pointer, "{}");
    Check(!MaintenanceExitPolicy.EnabledFor(exe), "missing target");
    File.WriteAllText(pointer, current.Replace("fixture", "previous", StringComparison.Ordinal));
    Check(!MaintenanceExitPolicy.EnabledFor(exe), "wrong target");
    File.WriteAllText(pointer, current);
    foreach (var invalid in new[] { "", "true", "PICOTOOPET_MAINTENANCE_EXIT_V1=ENABLED\n", "PICOTOOPET_MAINTENANCE_EXIT_V1=DISABLED" })
    {
        File.WriteAllText(policy, invalid);
        Check(!MaintenanceExitPolicy.EnabledFor(exe), "malformed/revoked policy ignored despite existing version pointer");
    }

    Check(MaintenanceExitPolicy.IsPristineHome("", "", "auto", "auto", "standard"), "connected default");
    Check(MaintenanceExitPolicy.IsPristineHome("", "", null, null, "standard"), "unpaired default");
    Check(!MaintenanceExitPolicy.IsPristineHome(" ", "", "auto", "auto", "standard"), "uncommitted model");
    Check(!MaintenanceExitPolicy.IsPristineHome("", "draft", "auto", "auto", "standard"), "live edit");
    Check(!MaintenanceExitPolicy.IsPristineHome("", "", "selected", "auto", "standard"), "nondefault template");
    Check(!MaintenanceExitPolicy.IsPristineHome("", "", "auto", "auto", "deep"), "nondefault depth");
    Console.WriteLine("PICOTOOPET_MAINTENANCE_EXIT_POLICY=PASS");
}
finally { root.Delete(recursive: true); }

static void Check(bool passed, string name)
{
    if (!passed) throw new InvalidOperationException(name);
}
