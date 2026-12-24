using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Markup;
using System.Xml.Linq;
using System.Windows.Threading;
using PicotooPet.Desktop.ViewModels;
using PicotooPet.Desktop.Views;

namespace PicotooPet.Desktop.Core.SmokeTests;

/// <summary>Explicit hosted native CI only. Synthetic bytes/metadata, not media decoding or real-film acceptance.</summary>
internal static class LocalEditorialReviewSmokeTests
{
    private static readonly int[] FirstShotTimeline = [0, 3];
    private static readonly int[] SecondShotTimeline = [3, 7];
    private static readonly int[] RepairNativeRaster = [320, 640];
    private static readonly int[] RepairDeliveryRaster = [640, 1280];
    private static string Hash(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
    private static JsonNode J(string path) => JsonNode.Parse(File.ReadAllText(path))!;
    private static void Write(string path, object value) => File.WriteAllText(path, JsonSerializer.Serialize(value));
    private static object Get(object view, string name)
        => view.GetType().GetProperty(name)?.GetValue(view) ?? throw new InvalidOperationException("Missing view field " + name);
    private static object Invoke(Type reader, string method, params object[] args)
    {
        var m = reader.GetMethod(method, BindingFlags.Public | BindingFlags.Static)
            ?? throw new InvalidOperationException("Missing method " + method);
        var task = (Task)(m.Invoke(null, args) ?? throw new InvalidOperationException("Missing result task"));
        task.GetAwaiter().GetResult();
        return Get(task, "Result");
    }

    private static void WaitUi(Task task)
    {
        if (!task.IsCompleted)
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            var frame = new DispatcherFrame();
            _ = task.ContinueWith(_ => dispatcher.BeginInvoke(new Action(() => frame.Continue = false)),
                CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            Dispatcher.PushFrame(frame);
        }
        task.GetAwaiter().GetResult();
    }

    private static T? FindVisual<T>(DependencyObject parent, Func<T, bool> predicate) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T t && predicate(t)) return t;
            if (FindVisual(child, predicate) is { } found) return found;
        }
        return null;
    }

    private static void Reject(Action run, string reason)
    {
        try { run(); }
        catch (TargetInvocationException ex) when (ex.InnerException is IOException or InvalidDataException or
            ArgumentException or System.Text.Json.JsonException or UnauthorizedAccessException) { return; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or
            System.Text.Json.JsonException or UnauthorizedAccessException) { return; }
        throw new InvalidOperationException("LOCAL_EDITORIAL_UNEXPECTED_ACCEPTANCE:" + reason);
    }


    // A second, unversioned historical producer pair has a distinct exact shape and filename.
    // These are deliberately invented synthetic bytes; no genuine project receipts or paths.
    private static string CheckRepairReceipt(Type reader, string project, string s1, string s2,
        string native, string preview, string outside)
    {
        var dir = Path.Combine(project, "private-repair"); Directory.CreateDirectory(dir);
        var repaired = Path.Combine(dir, "native-receipt.json");
        var repairedPreview = Path.Combine(dir, "preview-receipt.json");
        Write(repaired, new
        {
            native_file = native, native_sha256 = Hash(native), frames = 7, seconds = 7.0 / 24, fps = 24,
            native_raster = RepairNativeRaster, old_master_sha256 = Hash(s2),
            all_decoded_picture_matches_selected_sources = true, original_mix_pcm_all_identical = true,
            decoded_picture_sha256 = Hash(native), pcm_sha256 = Hash(s1),
            ledger = new[] {
                new { id = "X1", path = s1, sha256 = Hash(s1), timeline = FirstShotTimeline, frames = 3,
                    source = new { file = outside, sha256 = Hash(outside), source = "prior-unavailable", source_sha256 = Hash(s2) } },
                new { id = "X2", path = s2, sha256 = Hash(s2), timeline = SecondShotTimeline, frames = 4,
                    source = new { file = Path.Combine(dir, "unavailable-history.mp4"), sha256 = Hash(s2),
                        source = "prior-unavailable", source_sha256 = Hash(outside) } }
            },
            changed_footage = "local repair", status = "private actual R2; final independent QA required"
        });
        Write(repairedPreview, new {
            file = preview, sha256 = Hash(preview), bytes = 4, duration = 7.0 / 24, frames = 7, fps = 24,
            native_raster = RepairNativeRaster, delivery_raster = RepairDeliveryRaster,
            subtitle_ass_sha256 = Hash(s2), caption_cues = 2, native_sha256 = Hash(native),
            source_audio = "same authenticated original prior native mix, re-encoded AAC only",
            status = "private, final independent QA pending"
        });
        var original = File.ReadAllText(repaired);
        var originalPeer = File.ReadAllText(repairedPreview);
        object Read() => Invoke(reader, "ReadCutAsync", project, repaired, CancellationToken.None);
        object evidence;
        try { evidence = Read(); }
        catch (InvalidDataException ex) when (ex.Message == "LOCAL_EDITORIAL_ASSEMBLY_RECEIPT_REQUIRED")
        {
            // The previous native GREEN reader refuses the new filename before reading the pair.
            // Hosted test-only RED must fail at this specific regression, not an arbitrary failure.
            throw new InvalidOperationException("LOCAL_EDITORIAL_REPAIR_READER_RED: native receipt family unsupported", ex);
        }
        SmokeAssert.Equal(Hash(preview), Get(evidence, "MediaSha256").ToString(), "Repair preview actual bytes");
        SmokeAssert.Equal(Hash(repaired), Get(evidence, "ReceiptSha256").ToString(), "Original native receipt fingerprint");
        SmokeAssert.Equal(Hash(repairedPreview), Get(evidence, "RelatedReceiptSha256").ToString(), "Original paired preview fingerprint");
        SmokeAssert.Equal(7, (int)Get(evidence, "FrameCount"), "Repair timeline frame count");
        SmokeAssert.Equal("320x640", Get(evidence, "NativeGeometry").ToString(), "Native raster");
        SmokeAssert.Equal("640x1280", Get(evidence, "DeliveryGeometry").ToString(), "Delivery raster");
        SmokeAssert.Equal("NONE", Get(evidence, "Authority").ToString(), "Repair receipt cannot convey authority");
        SmokeAssert.Equal(false, (bool)Get(evidence, "CanQueue"), "Repair receipt never queues");
        SmokeAssert.Equal(false, (bool)Get(evidence, "CanPublish"), "Repair receipt never publishes");
        var rows = ((System.Collections.IEnumerable)Get(evidence, "Shots")).Cast<object>().ToArray();
        SmokeAssert.Equal(2, rows.Length, "Only top-level selected source rows, not embedded historical sources");
        SmokeAssert.Equal(3, (int)Get(rows[0], "EndFrame"), "First range");
        SmokeAssert.Equal(7, (int)Get(rows[1], "EndFrame"), "Complete range");
        SmokeAssert.Equal(Hash(s1), Get(rows[0], "SourceSha256").ToString(), "First actual selected bytes");
        SmokeAssert.Equal(Hash(s2), Get(rows[1], "SourceSha256").ToString(), "Second actual selected bytes");
        SmokeAssert.Equal(4L, (long)Get(rows[1], "SourceBytes"), "Measured selected bytes");
        var detail = Get(evidence, "Detail").ToString()!;
        SmokeAssert.True(detail.Contains("原生母带实测", StringComparison.Ordinal) &&
            detail.Contains("未核验历史溯源", StringComparison.Ordinal), "State measured native length and unverified embedded provenance");

        void RejectNative(string reason, Action<JsonNode> mutate)
        {
            var j = JsonNode.Parse(original)!; mutate(j); Write(repaired, j);
            Reject(() => Read(), reason); File.WriteAllText(repaired, original);
        }
        void RejectPeer(string reason, Action<JsonNode> mutate)
        {
            var j = JsonNode.Parse(originalPeer)!; mutate(j); Write(repairedPreview, j);
            Reject(() => Read(), reason); File.WriteAllText(repairedPreview, originalPeer);
        }
        RejectNative("unknown repair schema version", j => j["schema_version"] = "unknown");
        RejectNative("hybrid old and new shape", j => j["shot_ledgers"] = new JsonArray());
        RejectNative("missing required repair claim", j => j.AsObject().Remove("original_mix_pcm_all_identical"));
        RejectNative("not private native state", j => j["status"] = "public");
        RejectNative("false historical frame claim", j => j["all_decoded_picture_matches_selected_sources"] = false);
        RejectNative("wrong native master hash", j => j["native_sha256"] = Hash(s1));
        RejectNative("duplicate selected id", j => j["ledger"]![1]!["id"] = "X1");
        RejectNative("incomplete timeline", j => j["ledger"]![1]!["timeline"]![0] = 4);
        RejectNative("bad native duration", j => j["seconds"] = 7.0);
        RejectNative("wrong integer kind", j => j["frames"] = "7");
        RejectNative("non-integer frame count", j => j["frames"] = 7.5);
        RejectNative("wrong raster type", j => j["native_raster"] = "320x640");
        RejectNative("wrong raster length", j => j["native_raster"]!.AsArray().Add(320));
        RejectNative("bad historical lexical digest", j => j["old_master_sha256"] = "invalid");
        RejectNative("wrong row range shape", j => j["ledger"]![0]!["timeline"] = new JsonArray(0));
        RejectNative("wrong type of ignored provenance object", j => j["ledger"]![0]!["source"] = "history");
        RejectNative("unknown row field", j => j["ledger"]![0]!["another_source"] = new JsonObject());
        RejectNative("selected source escape", j => j["ledger"]![0]!["path"] = outside);
        RejectNative("formal authority nested in opaque history",
            j => j["ledger"]![0]!["source"]!["approval_id"] = "not-authority");
        RejectPeer("wrong master peer", j => j["native_sha256"] = Hash(s2));
        RejectPeer("mismatched peer native geometry", j => j["native_raster"]![0] = 321);
        RejectPeer("mismatched peer FPS", j => j["fps"] = 25);
        RejectPeer("mismatched peer frame count", j => j["frames"] = 6);
        RejectPeer("bad delivery duration", j => j["duration"] = 10.0);
        RejectPeer("mismatched preview length", j => j["bytes"] = 3);
        RejectPeer("not private peer state", j => j["status"] = "public");
        RejectPeer("mixed old preview shape", j => j["actual_frames"] = 7);
        File.WriteAllText(repaired, original.Insert(original.LastIndexOf('}'), ",\"frames\":7"));
        Reject(() => Read(), "duplicate native JSON key"); File.WriteAllText(repaired, original);
        File.WriteAllText(repairedPreview, originalPeer.Insert(originalPeer.LastIndexOf('}'), ",\"fps\":24"));
        Reject(() => Read(), "duplicate preview JSON key"); File.WriteAllText(repairedPreview, originalPeer);
        var unrelated = Path.Combine(dir, "other.json"); File.WriteAllText(unrelated, original);
        Reject(() => Invoke(reader, "ReadCutAsync", project, unrelated, CancellationToken.None), "unknown file name");
        foreach (var media in new[] { s1, native, preview })
        {
            var bytes = File.ReadAllBytes(media);
            try { File.WriteAllBytes(media, new byte[] { 99, 98, 97, 96 }); Reject(() => Read(), "tampered selected bytes"); }
            finally { File.WriteAllBytes(media, bytes); }
        }
        SmokeAssert.True(File.ReadAllText(repaired) == original && File.ReadAllText(repairedPreview) == originalPeer,
            "Native reader never rewrites producer receipts");
        return repaired;
    }

    private static ResourceDictionary LoadCheckedInAppResources(Assembly desktop)
    {
        // Only the exact checked-in Application.Resources children are read as dictionaries.
        // Never instantiate the production App, load the Application x:Class, or call its InitializeComponent.
        // WPF's dispatcher queues OnStartup even before Application.Run, so a production App is unsafe here.
        var path = Path.Combine(AppContext.BaseDirectory, "local-editorial-smoke.App.xaml");
        var source = XDocument.Load(path, LoadOptions.PreserveWhitespace).Root
            ?? throw new InvalidDataException("Missing source app resources");
        XNamespace wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        SmokeAssert.True(source.Name == wpf + "Application" &&
            (string?)source.Attribute(xaml + "Class") == "PicotooPet.Desktop.App",
            "Exact production Application source copied at native build");
        var children = source.Element(wpf + "Application.Resources")
            ?? throw new InvalidDataException("Production resources missing");
        var qualified = source.Attributes().Where(a => a.IsNamespaceDeclaration
            && a.Value.StartsWith("clr-namespace:PicotooPet.Desktop", StringComparison.Ordinal)
            && !a.Value.Contains(";assembly=", StringComparison.Ordinal))
            .ToDictionary(a => a.Value, a => a.Value + ";assembly=" + desktop.GetName().Name, StringComparer.Ordinal);
        var names = source.Attributes().Where(a => a.IsNamespaceDeclaration).Select(a =>
            new XAttribute(a.Name, qualified.GetValueOrDefault(a.Value, a.Value)));
        var dictionary = new XElement(wpf + "ResourceDictionary", names, children.Elements());
        // LINQ to XML preserves each expanded XName, not just textual prefixes. If only the xmlns
        // declarations are changed, serialization silently reintroduces the old unqualified CLR
        // namespace for deferred template children. Rebase those actual names without changing
        // the checked-in template structure, values, binding expressions or any other namespaces.
        foreach (var element in dictionary.Descendants())
        {
            if (qualified.TryGetValue(element.Name.NamespaceName, out var ns))
                element.Name = XName.Get(element.Name.LocalName, ns);
            foreach (var attribute in element.Attributes().ToArray())
            {
                if (attribute.IsNamespaceDeclaration && qualified.TryGetValue(attribute.Value, out var declaration))
                    attribute.Value = declaration;
                else if (qualified.TryGetValue(attribute.Name.NamespaceName, out var attributeNamespace))
                {
                    var replacement = new XAttribute(XName.Get(attribute.Name.LocalName, attributeNamespace), attribute.Value);
                    attribute.Remove();
                    element.Add(replacement);
                }
            }
        }
        SmokeAssert.True(dictionary.Descendants().All(e => !qualified.ContainsKey(e.Name.NamespaceName)),
            "All actual native template element names are assembly-qualified for the inert smoke assembly");
        return (ResourceDictionary)XamlReader.Parse(dictionary.ToString(SaveOptions.DisableFormatting));
    }

    public static void Run() => RunCore(restrictedEvaluation: false, interactive: false);

    internal static void RunEvaluation(bool interactive) =>
        RunCore(restrictedEvaluation: true, interactive: interactive);

    private static void RunCore(bool restrictedEvaluation, bool interactive)
    {
        // The test-only patch must compile on the unchanged baseline. Hosted RED command
        // must fail at this exact missing-reader marker, not simply any nonzero status.
        var assembly = typeof(FilmStudioPageViewModel).Assembly;
        var reader = assembly.GetType("PicotooPet.Desktop.Services.LocalEditorialReviewReader")
            ?? throw new InvalidOperationException("LOCAL_EDITORIAL_REVIEW_RED: reader absent on baseline");
        var panelType = assembly.GetType("PicotooPet.Desktop.Views.LocalEditorialReviewPanel")
            ?? throw new InvalidOperationException("LOCAL_EDITORIAL_REVIEW_RED: native panel absent");

        // The async Main wrapper is not guaranteed to enter STA. Follow the existing WPF smoke
        // pattern and keep the actual inert Application and every dispatcher operation on one STA.
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { RunOnStaThread(assembly, reader, panelType, restrictedEvaluation, interactive); }
            catch (Exception ex) { failure = ex; }
        });
        thread.IsBackground = true;
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(TimeSpan.FromMinutes(interactive ? 16 : 3)))
            throw new TimeoutException("Local editorial synthetic STA test failed to complete");
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static void RunOnStaThread(Assembly assembly, Type reader, Type panelType,
        bool restrictedEvaluation, bool interactive)
    {
        SmokeAssert.True(Thread.CurrentThread.GetApartmentState() == ApartmentState.STA, "Dedicated native STA");
        // A standalone plain WPF Application cannot dispatch PicotooPet.Desktop.App.OnStartup.
        // Load source resources only, with production type namespaces explicitly assembly-qualified.
        SmokeAssert.True(Application.Current is null, "Run solely in a fresh hosted smoke process");
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources = LoadCheckedInAppResources(assembly);
        // Explicitly keep asynchronous VM completion on the STA dispatcher so the navigation-cancel
        // assertion does not race a worker-thread continuation outside a running WPF Application.
        var priorContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        SmokeAssert.True(Application.Current?.GetType() == typeof(Application), "Inert WPF host, no production App");
        var vm = FilmStudioPageViewModel.CreateForSmokeTest();
        var local = Get(vm, "LocalEditorial");
        var key = new DataTemplateKey(typeof(FilmStudioPageViewModel));
        var template = app.TryFindResource(key) as DataTemplate
            ?? throw new InvalidOperationException("Exact FilmStudio implicit DataTemplate key absent from source resources");
        var host = new NavigationContentHost();
        // Match the existing NavigationContentRendering smoke: explicit layout of the real host,
        // then assign the page as delayed navigation content. Keep implicit template selection.
        var layoutRoot = new Border { Width = 960, Height = 680, Child = host };
        Exception? navigationFault = null;
        host.NavigationFaulted += (_, e) => navigationFault = e.Exception;
        var window = new Window
        {
            Content = layoutRoot, Width = 960, Height = 680, ShowActivated = false,
            ShowInTaskbar = interactive,
            // Prevent input before the evaluation-specific surface restriction is verified.
            IsEnabled = !restrictedEvaluation,
        };
        void Layout()
        {
            layoutRoot.Measure(new Size(960, 680));
            layoutRoot.Arrange(new Rect(0, 0, 960, 680));
            layoutRoot.UpdateLayout();
            window.UpdateLayout();
            window.Dispatcher.Invoke(static () => { }, DispatcherPriority.DataBind);
            window.Dispatcher.Invoke(static () => { }, DispatcherPriority.ApplicationIdle);
            layoutRoot.UpdateLayout();
            if (navigationFault is not null)
                throw new InvalidOperationException("Actual FilmStudio navigation layout failed", navigationFault);
        }
        Layout();
        window.Show();
        Layout();
        SmokeAssert.True(ReferenceEquals(template, host.TryFindResource(key)),
            "Existing NavigationContentHost resolves the source implicit DataTemplate");
        host.Content = vm;
        Layout();
        SmokeAssert.True(Application.Current?.GetType() == typeof(Application),
            "Dispatcher processing cannot invoke production App.OnStartup");
        var panel = FindVisual<UserControl>(host, x => x.GetType() == panelType)
            ?? throw new InvalidOperationException("Production FilmStudio DataTemplate missing native editorial panel; "
                + "host visual children=" + VisualTreeHelper.GetChildrenCount(host));
        SmokeAssert.True(ReferenceEquals(panel.DataContext, local), "Actual FilmStudio binding uses its local viewmodel");
        SmokeAssert.True(panel.FindName("OpenTimelineButton") is Button
            && panel.FindName("OpenCompatibilityButton") is Button
            && panel.FindName("OpenFeedbackButton") is Button, "Existing FilmStudio template exposes read-only actions");
        var expander = FindVisual<Expander>(panel, _ => true)
            ?? throw new InvalidOperationException("Missing local editorial expander");
        expander.IsExpanded = true;
        Layout();
        var grid = (DataGrid)(panel.FindName("EditorialRows")
            ?? throw new InvalidOperationException("Missing EDL grid"));
        SmokeAssert.Equal("NONE", Get(local, "Authority").ToString(), "Local VM never Core authority");

        if (restrictedEvaluation)
        {
            // Keep the exact native FilmStudio template and LocalEditorial panel instance.
            // In private engineering evaluation mode no neighbouring production/creative/asset UI
            // may receive input. Fail closed if the established sibling structure cannot be found.
            var stack = VisualTreeHelper.GetParent(panel) as StackPanel
                ?? throw new InvalidOperationException("Unrecognized FilmStudio sibling structure");
            var foreign = stack.Children.Cast<UIElement>().Where(x => !ReferenceEquals(x, panel)).ToArray();
            SmokeAssert.True(foreign.Any(x => x is FilmStudioAssetPanel) &&
                foreign.Any(x => x is CreativeIntelligencePanel) && foreign.Any(x => x is ProductionPanel),
                "Exact existing native non-editorial siblings located for isolation");
            foreach (var foreignElement in foreign)
            {
                foreignElement.IsEnabled = false;
                foreignElement.Visibility = Visibility.Collapsed;
                foreignElement.IsHitTestVisible = false;
            }
            SmokeAssert.True(foreign.All(x => !x.IsEnabled && !x.IsHitTestVisible &&
                x.Visibility == Visibility.Collapsed), "All non-editorial siblings disabled, hidden and noninteractive");
            window.Title = "PicotooPet 本地剪辑工程验收 · 只读 · 非正式软件";
            window.IsEnabled = true;
            Layout();
            SmokeAssert.True(Application.Current?.GetType() == typeof(Application) && panel.IsEnabled &&
                panel.IsLoaded && ReferenceEquals(panel.DataContext, local), "Inert native editorial-only input surface");
            if (interactive)
            {
                // Explicit local file selectors in the existing panel are the only input surface;
                // no private paths are accepted from process arguments. No production App.Run.
                // This is an engineering acceptance session, never a user installation.
                var frame = new DispatcherFrame();
                window.Closed += (_, _) => frame.Continue = false;
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(15) };
                timer.Tick += (_, _) => window.Close();
                timer.Start();
                try { window.Activate(); Dispatcher.PushFrame(frame); }
                finally
                {
                    timer.Stop();
                    SynchronizationContext.SetSynchronizationContext(priorContext);
                }
                return;
            }
        }

        var root = Path.Combine(Path.GetTempPath(), "picotoo-editorial-synthetic-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var project = Path.Combine(root, "project"); Directory.CreateDirectory(project);
        var sibling = Path.Combine(root, "project-sibling"); Directory.CreateDirectory(sibling);
        var outside = Path.Combine(sibling, "outside.mp4");
        var s1 = Path.Combine(project, "s1.mp4"); var s2 = Path.Combine(project, "s2.mp4");
        var native = Path.Combine(project, "native.mkv"); var preview = Path.Combine(project, "preview.mp4");
        var edl = Path.Combine(project, "assembly-receipt.json"); var pr = Path.Combine(project, "preview-receipt.json");
        var diag = Path.Combine(project, "diagnosis.json"); var note = Path.Combine(project, "feedback.json");
        try
        {
            File.WriteAllBytes(s1, new byte[] { 1, 2, 3, 4 }); File.WriteAllBytes(s2, new byte[] { 4, 3, 2, 1 });
            File.WriteAllBytes(native, new byte[] { 5, 6, 7, 8 }); File.WriteAllBytes(preview, new byte[] { 8, 7, 6, 5 });
            File.WriteAllBytes(outside, File.ReadAllBytes(s1));
            Write(edl, new
            {
                mode = "full", file = native, sha256 = Hash(native), bytes = 4, frames = 7,
                fps = 24, picture_native = "320x640", actual_frames_match_selected_sources = true,
                actual_audio_pcm_matches_original_segments = true, decoded_frame_sequence_sha256 = Hash(native),
                original_audio_sha256 = Hash(s1), decoded_pcm_sha256 = Hash(s2),
                shot_ledgers = new[] {
                    new { id = "S1", path = s1, sha256 = Hash(s1), timeline = FirstShotTimeline, frames = 3 },
                    new { id = "S2", path = s2, sha256 = Hash(s2), timeline = SecondShotTimeline, frames = 4 } }
            });
            Write(pr, new { file = preview, sha256 = Hash(preview), bytes = 4, actual_frames = 7, fps = 24,
                preview_size = "640x1280", true_native_source = "320x640", English_caption_cues = 2,
                source_native_master_sha256 = Hash(native), release = "private review only, not published" });
            var originalEdl = File.ReadAllText(edl);
            var originalPr = File.ReadAllText(pr);
            object Cut() => Invoke(reader, "ReadCutAsync", project, edl, CancellationToken.None);
            object Compat() => Invoke(reader, "ReadCompatibilityAsync", preview, diag, CancellationToken.None);

            var cut = Cut();
            SmokeAssert.Equal(7, (int)Get(cut, "FrameCount"), "Receipt-selected 7 frames, not fabricated frames");
            SmokeAssert.Equal(Hash(preview), Get(cut, "MediaSha256").ToString(), "Matches selected media");
            SmokeAssert.Equal("NONE", Get(cut, "Authority").ToString(), "No authority");
            SmokeAssert.Equal(false, (bool)Get(cut, "CanPublish"), "Never publish");
            SmokeAssert.Equal(2, ((System.Collections.IEnumerable)Get(cut, "Shots")).Cast<object>().Count(), "Exact ledger rows");
            File.WriteAllBytes(s1, new byte[] { 9, 9, 9, 9 }); Reject(() => Cut(), "wrong selected shot bytes");
            File.WriteAllBytes(s1, new byte[] { 1, 2, 3, 4 });
            foreach (var illegalPath in new[] { outside, s1 + ":stream", @"\\invalid\share\a.mp4", @"..\outside.mp4" })
            {
                var tamper = JsonNode.Parse(originalEdl)!;
                tamper["shot_ledgers"]![0]!["path"] = illegalPath;
                Write(edl, tamper); Reject(() => Cut(), "outside/ADS/network/relative path");
            }
            var bad = JsonNode.Parse(originalEdl)!; bad["shot_ledgers"]![1]!["timeline"]![0] = 4;
            Write(edl, bad); Reject(() => Cut(), "gap");
            bad = JsonNode.Parse(originalEdl)!; bad["production_job_id"] = "synthetic-not-authority";
            Write(edl, bad); Reject(() => Cut(), "formal job field");
            bad = JsonNode.Parse(originalEdl)!; bad["shot_ledgers"]![0]!["source"] = new JsonObject { ["GPU_AUTHORIZED"] = true };
            Write(edl, bad); Reject(() => Cut(), "nested mixed-case authority");
            bad = JsonNode.Parse(originalEdl)!; bad["status"] = "PUBLISHED";
            Write(edl, bad); Reject(() => Cut(), "inconsistent legacy envelope");
            File.WriteAllText(edl, originalEdl);
            File.WriteAllText(pr, originalPr.Insert(originalPr.LastIndexOf('}'), ",\"bytes\":4"));
            Reject(() => Cut(), "duplicate JSON key");
            File.WriteAllText(pr, originalPr);

            // Actual directory pin check: an opened root cannot be renamed while its identity is held.
            var chainType = assembly.GetType("PicotooPet.Desktop.Services.LocalEditorialDirectoryChain")
                ?? throw new InvalidOperationException("Directory witness type missing");
            using (var pin = (IDisposable)(Activator.CreateInstance(chainType, BindingFlags.Instance |
                BindingFlags.NonPublic, binder: null, args: [project], culture: null)
                ?? throw new InvalidOperationException("Directory witness did not open")))
            {
                Reject(() => Directory.Move(project, Path.Combine(root, "renamed")), "pinned project directory rename");
            }
            var identityType = assembly.GetType("PicotooPet.Desktop.Services.LocalEditorialIdentity")
                ?? throw new InvalidOperationException("Directory identity type missing");
            var mode = identityType.GetMethod("RequireCaseInsensitive", BindingFlags.NonPublic | BindingFlags.Static)
                ?? throw new InvalidOperationException("Case mode gate missing");
            _ = mode.Invoke(null, [0u]);
            Reject(() => mode.Invoke(null, [1u]), "case-sensitive NTFS directory flag");

            // A direct leaf witness must reject a synthetic file reparse point at its first open.
            // Bypass the reader's earlier path prefilter intentionally; no actual race or real file involved.
            var filePinType = assembly.GetType("PicotooPet.Desktop.Services.LocalEditorialPinnedFile")
                ?? throw new InvalidOperationException("Leaf witness type missing");
            using (var chain = (IDisposable)(Activator.CreateInstance(chainType, BindingFlags.Instance |
                BindingFlags.NonPublic, binder: null, args: [project], culture: null)
                ?? throw new InvalidOperationException("Directory witness did not open")))
            {
                IDisposable Leaf(string path) => (IDisposable)(Activator.CreateInstance(filePinType, BindingFlags.Instance |
                    BindingFlags.NonPublic, binder: null, args: [path, chain], culture: null)
                    ?? throw new InvalidOperationException("File witness did not open"));
                using (var leaf = Leaf(s1))
                {
                    var stream = (FileStream)(filePinType.GetProperty("Stream", BindingFlags.Instance |
                        BindingFlags.NonPublic)?.GetValue(leaf) ?? throw new InvalidOperationException("Pinned stream missing"));
                    SmokeAssert.Equal(Hash(s1), Convert.ToHexStringLower(SHA256.HashData(stream)), "Hash comes from pinned regular leaf");
                    Reject(() => File.Move(s1, Path.Combine(project, "renamed-source.mp4")), "pinned regular file rename");
                }
                Reject(() => { using var leaf = Leaf(outside); }, "file handle not descended from pinned parent");
                var link = Path.Combine(project, "synthetic-link.mp4");
                try
                {
                    // Required hosted CI assertion: if the runner cannot create a synthetic file symlink,
                    // this setup fails rather than reporting coverage of an untested no-follow branch.
                    File.CreateSymbolicLink(link, s1);
                    try
                    {
                        using var leaf = Leaf(link);
                        throw new InvalidOperationException("LOCAL_EDITORIAL_UNEXPECTED_ACCEPTANCE: leaf reparse");
                    }
                    catch (TargetInvocationException ex) when (ex.InnerException is UnauthorizedAccessException
                        { Message: "WORKER_KEY_REPARSE_OR_TYPE_INVALID" }) { }
                }
                finally
                {
                    if (File.Exists(link)) File.Delete(link);
                }
            }

            // v1 supported full synthetic coverage: derived target set for seven frames, no changes.
            int[] selects = [0, 2, 3, 5, 6];
            int[] seeks = [0, 3, 6];
            Write(diag, new { diagnostic_version = 1, status = "sample_consistent", sha256 = Hash(preview),
                size = 4, frame_count = 7, stream = new { width = 640, height = 1280, avg_frame_rate = "24/1" },
                format_transitions = Array.Empty<object>(), reasons = Array.Empty<object>(), select_targets = selects,
                default_select = new { all_exact = true, count = selects.Length, expected_count = selects.Length,
                    actual = selects.Select((x, i) => new { observed_sample_index = i, expected_in_order = x, exact_at_expected_position = true }).ToArray() },
                time_seek = seeks.Select(x => new { target = x, exact = true, found = true }).ToArray(),
                publish_approved = false });
            var originalDiag = File.ReadAllText(diag);
            var compatibility = Compat();
            SmokeAssert.Equal("sample_consistent", Get(compatibility, "CompatibilityStatus").ToString(), "Matching advisory receipt and covered samples");
            SmokeAssert.Equal(0, ((System.Collections.IEnumerable)Get(compatibility, "Shots")).Cast<object>().Count(), "Media-only view cannot invent EDL");
            var dx = J(diag); dx["sha256"] = Hash(s1); Write(diag, dx); Reject(() => Compat(), "wrong media report");
            dx = JsonNode.Parse(originalDiag)!; dx["publish_approved"] = true; Write(diag, dx); Reject(() => Compat(), "false approval");
            dx = JsonNode.Parse(originalDiag)!; dx["diagnostic_version"] = 2; Write(diag, dx); Reject(() => Compat(), "unrecognized version");
            dx = JsonNode.Parse(originalDiag)!; dx["default_select"]!["all_exact"] = false; Write(diag, dx);
            Reject(() => Compat(), "self-inconsistent select claim");
            dx = JsonNode.Parse(originalDiag)!; dx["time_seek"]!.AsArray().RemoveAt(1); Write(diag, dx);
            SmokeAssert.Equal("unverified", Get(Compat(), "CompatibilityStatus").ToString(), "Incomplete expected seek coverage is unverified");
            dx = JsonNode.Parse(originalDiag)!; dx["default_select"]!["all_exact"] = false;
            dx["default_select"]!["actual"]![2]!["exact_at_expected_position"] = false; dx["status"] = "suspect"; Write(diag, dx);
            SmokeAssert.Equal("suspect", Get(Compat(), "CompatibilityStatus").ToString(), "Suspect remains advisory");
            File.WriteAllText(diag, originalDiag);

            // No face issue can be inferred from false approval flags; only an explicit code or legacy note.
            Write(note, new { schema_version = "picotoo.editorial.local-feedback.v1",
                real_output_sha256 = Hash(preview), real_output_bytes = 4,
                candidate_release_authorized = false, user_face_acceptance = false });
            var feedback = Invoke(reader, "ReadFaceFeedbackAsync", note, cut, CancellationToken.None).ToString()!;
            SmokeAssert.True(feedback.Contains("未记录可识别", StringComparison.Ordinal) &&
                !feedback.Contains("脸部", StringComparison.Ordinal) && !feedback.Contains("R2", StringComparison.Ordinal),
                "False flags do not assert a defect");
            Write(note, new { schema_version = "picotoo.editorial.local-feedback.v1",
                real_output_sha256 = Hash(preview), real_output_bytes = 4,
                candidate_release_authorized = false, user_face_acceptance = false,
                review_issue_code = "FACE_DEFECT_REPORTED", retake_state = "R2_PENDING" });
            SmokeAssert.True(Invoke(reader, "ReadFaceFeedbackAsync", note, cut, CancellationToken.None).ToString()!
                .Contains("待R2修复", StringComparison.Ordinal), "Explicit matching local issue");
            // Legacy free prose must not be interpreted as a face finding merely because
            // the last characters happen to be a known status, including explicit negation.
            void Legacy(string statement) => Write(note, new {
                version = "1.0.0+B1/private-local-candidate-R2-status",
                real_output_sha256 = Hash(preview), real_output_bytes = 4,
                candidate_release_authorized = false, user_face_acceptance = false,
                user_review_status = statement });
            Legacy("不能断言人物脸部验收未通过，待R2修复");
            SmokeAssert.True(Invoke(reader, "ReadFaceFeedbackAsync", note, cut, CancellationToken.None).ToString()!
                .Contains("未记录可识别的", StringComparison.Ordinal), "Legacy negated suffix is not a defect");
            Legacy("人物脸部验收未通过，待R2修复");
            SmokeAssert.True(Invoke(reader, "ReadFaceFeedbackAsync", note, cut, CancellationToken.None).ToString()!
                .Contains("待R2修复", StringComparison.Ordinal), "Exact canonical legacy status remains advisory");
            // Same byte content at the same name is not the same identity.
            var archived = Path.Combine(project, "old-preview.mp4");
            File.Move(preview, archived);
            File.WriteAllBytes(preview, File.ReadAllBytes(archived));
            Reject(() => Invoke(reader, "ReadFaceFeedbackAsync", note, cut, CancellationToken.None), "same-byte replacement after snapshot");
            File.Delete(preview); File.Move(archived, preview);

            var load = local.GetType().GetMethod("LoadCutAsync") ?? throw new InvalidOperationException("Missing VM load");
            Task StartLoad() => (Task)(load.Invoke(local, [project, edl]) ?? throw new InvalidOperationException("Missing VM task"));
            void LoadVm() => WaitUi(StartLoad());
            object? Current() => local.GetType().GetProperty("Current")?.GetValue(local);
            var nativeRepairReceipt = CheckRepairReceipt(reader, project, s1, s2, native, preview, outside);
            WaitUi((Task)(load.Invoke(local, [project, nativeRepairReceipt])
                ?? throw new InvalidOperationException("Missing native repair VM task")));
            Layout();
            SmokeAssert.True(Current() is not null && grid.Items.Count == 2 &&
                Get(Current()!, "ReceiptSha256").ToString() == Hash(nativeRepairReceipt),
                "Actual existing FilmStudio grid renders the repair receipt, not prior evidence");
            var repairOriginal = File.ReadAllText(nativeRepairReceipt);
            var repairBad = JsonNode.Parse(repairOriginal)!;
            repairBad["ledger"]![0]!["sha256"] = Hash(s2);
            Write(nativeRepairReceipt, repairBad);
            try
            {
                WaitUi((Task)(load.Invoke(local, [project, nativeRepairReceipt])
                    ?? throw new InvalidOperationException("Missing native repair VM task")));
                Layout();
                SmokeAssert.True(Current() is null && grid.Items.Count == 0 &&
                    Get(local, "Status").ToString()!.Contains("未通过核对", StringComparison.Ordinal),
                    "Damaged repair source clears prior visible evidence");
            }
            finally { File.WriteAllText(nativeRepairReceipt, repairOriginal); }
            LoadVm(); Layout();
            SmokeAssert.True(Current() is not null && grid.Items.Count == 2 &&
                grid.ItemsSource is System.Collections.IEnumerable, "Actual template row binding renders two ledger rows");
            File.WriteAllBytes(s2, new byte[] { 9, 8, 7, 6 }); LoadVm(); Layout();
            SmokeAssert.True(Current() is null && grid.Items.Count == 0 &&
                Get(local, "Status").ToString()!.Contains("未通过核对", StringComparison.Ordinal), "Mismatch clears old evidence and grid");
            File.WriteAllBytes(s2, new byte[] { 4, 3, 2, 1 });
            LoadVm();
            var wrong = J(note); wrong["real_output_sha256"] = Hash(s1); Write(note, wrong);
            var loadFeedback = local.GetType().GetMethod("ReadFaceFeedbackAsync") ?? throw new InvalidOperationException("Missing VM note");
            WaitUi((Task)(loadFeedback.Invoke(local, [note]) ?? throw new InvalidOperationException("Missing note task")));
            SmokeAssert.True(Current() is null && Get(local, "Feedback").ToString() == "", "Wrong note clears prior snapshot");
            var stillBound = panelType.GetMethod("StillBound", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("Missing modal-selection binding guard");
            SmokeAssert.True((bool)(stillBound.Invoke(panel, [local]) ?? false), "Current loaded panel may receive dialog result");
            var loading = StartLoad();
            SmokeAssert.True((bool)Get(local, "IsBusy"), "Read scheduled in UI");
            // Simulate actual route replacement while the asynchronous read is pending.
            host.Content = "different navigation content";
            Layout(); WaitUi(loading); Layout();
            SmokeAssert.True(!panel.IsLoaded && Current() is null && Get(local, "Feedback").ToString() == "",
                "Unloading actual FilmStudio template cancels and prevents stale rows");
            SmokeAssert.True(!(bool)(stillBound.Invoke(panel, [local]) ?? true), "Unloaded panel rejects delayed dialog result");
            SmokeAssert.True(File.ReadAllText(edl) == originalEdl && File.ReadAllText(pr) == originalPr, "Reader never writes original receipts");
        }
        finally
        {
            try { window.Close(); }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(priorContext);
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        }
    }
}
