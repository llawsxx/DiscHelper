// Build DiscHelper in Debug, then compile this check beside DiscHelper.exe.
// csc /nologo /out:DiscHelper\bin\Debug\Mp4SegmentManifestChecks.exe /r:DiscHelper\bin\Debug\DiscHelper.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll tests\Mp4SegmentManifestChecks.cs
// .\DiscHelper\bin\Debug\Mp4SegmentManifestChecks.exe
// An optional Settings.xml path also checks migration and header generation using an existing source video.
using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using System.Xml.Serialization;
using DiscHelper;

internal static class Mp4SegmentManifestChecks
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private static int passed;
    private static string source;

    [STAThread]
    private static int Main(string[] args)
    {
        string previous = Environment.CurrentDirectory;
        string scratch = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(typeof(MainUI).Assembly.Location),
            "..", "..", "obj", "mp4-manifest-checks-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(scratch);
        Environment.CurrentDirectory = scratch;
        try
        {
            byte[] bytes = new byte[96];
            bytes[3] = 8;
            System.Text.Encoding.ASCII.GetBytes("moov").CopyTo(bytes, 4);
            bytes[11] = 88;
            System.Text.Encoding.ASCII.GetBytes("mdat").CopyTo(bytes, 12);
            File.WriteAllBytes("movie.mp4", bytes);
            source = Path.GetFullPath("movie.mp4");
            CheckMigrationAndOutput();
            CheckRecoveryValidation();
            CheckAllocationAndRemoval();
            CheckMov();
            CheckManifestDeletion();
            if (args.Length > 0) CheckExistingConfiguration(Path.GetFullPath(args[0]));
            Console.WriteLine("Passed " + passed + " checks. Artifacts in " + scratch);
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        finally { Environment.CurrentDirectory = previous; }
    }

    private static Settings Full()
    {
        var settings = new Settings { GenerateMp4PlaybackHeaders = true, GenerateFileList = true, SkipLastDisc = true };
        for (int index = 1; index <= 6; index++)
            settings.SavedDiscs.Add(new PersistedDiscItem
            {
                Name = "D" + index, Capacity = 16, IsAvailable = true,
                FileItems = new List<PersistedFileItem> { new PersistedFileItem
                {
                    Name = source, DestName = Path.GetFileName(source) + ".Segment_" + index + "_of_6", StartPos = (index - 1) * 16,
                    Size = 16, CreateTime = DateTime.UtcNow, FileId = 7
                } }
            });
        settings.SavedDiscs.Add(new PersistedDiscItem { Name = "Protected", IsAvailable = true, Capacity = 1000 });
        return settings;
    }

    private static Settings Partial(Settings full)
    {
        var settings = new Settings { GenerateMp4PlaybackHeaders = true, GenerateFileList = true, SkipLastDisc = true };
        settings.SavedDiscs.Add(full.SavedDiscs[5]);
        settings.SavedDiscs.Add(full.SavedDiscs[6]);
        settings.ConfigHistory.Add(new SettingsHistoryEntry { SavedAt = DateTime.Now, Snapshot = full.CreateSnapshot() });
        return settings;
    }

    private static void WriteLegacy(Settings settings, string path)
    {
        using (var writer = new StreamWriter(path)) new XmlSerializer(typeof(Settings)).Serialize(writer, settings);
        File.WriteAllText(path, File.ReadAllText(path).Replace("<Mp4SegmentManifests />", ""));
    }

    private static void CheckMigrationAndOutput()
    {
        WriteLegacy(Partial(Full()), "Settings.xml");
        using (var ui = new MainUI())
        {
            Settings loaded = Field<Settings>(ui, "AllSettings");
            Assert(loaded.Mp4SegmentManifests.Count == 1 && loaded.Mp4SegmentManifests[0].Segments.Count == 6 &&
                loaded.NeedsMp4ManifestSave, "A legacy tail-only configuration recovers all six segments from its history");
            Assert((bool)Call(ui, "SaveCurrentSettings", false), "Migrated manifests save even when UI settings are unchanged");
        }
        Settings settings = Settings.LoadSettings("Settings.xml");
        Assert(!settings.NeedsMp4ManifestSave && settings.Mp4SegmentManifests.Count == 1,
            "A saved manifest reloads without needing another migration");
        settings.ConfigHistory.Clear();
        Assert(settings.SaveSettings("Settings.xml"), "Configuration saves after removing the entire history");
        settings = Settings.LoadSettings("Settings.xml");
        Assert(settings.ConfigHistory.Count == 0 && Resolve(settings).Segments.Count == 6,
            "The complete map survives loss of history and removal of earlier discs");
        SettingsSnapshot snapshot = settings.CreateSnapshot();
        SettingsSnapshot clone = snapshot.CreateSnapshot();
        clone.Mp4SegmentManifests[0].Segments[0].Length++;
        Assert(!snapshot.ContentEquals(clone) && settings.Mp4SegmentManifests[0].Segments[0].Length == 16,
            "Snapshots deep-copy segment records and compare manifest changes");
        Assert(snapshot.ContentEquals(snapshot.ToSettings().CreateSnapshot()),
            "Snapshot restoration retains the complete segment manifest");
        using (var ui = new MainUI())
        {
            Field<TextBox>(ui, "TxtOutputPath").Text = "tail-output";
            object tail = Field<ListBox>(ui, "LstDiscs").Items[0];
            RunOutput(ui, tail);
            string folder = Path.Combine("tail-output", "D6");
            Mp4PlaybackMetadata metadata = ReadMetadata(Path.Combine(folder, "movie.mp4.dhmp4.xml"));
            Assert(File.Exists(Path.Combine(folder, "movie.mp4.dhmp4.header")) && metadata.Segments.Count == 6 &&
                metadata.Segments[0].Offset == 0 && metadata.Segments[5].Index == 6 &&
                metadata.Segments[5].Total == 6 && metadata.Segments[5].Offset == 80 && metadata.OriginalLength == 96,
                "Output of only segment six writes a header and the original six-segment metadata");
            Assert(!Directory.Exists(Path.Combine("tail-output", "D1")) &&
                !Directory.Exists(Path.Combine("tail-output", "Protected")) &&
                !File.Exists(Path.Combine("tail-output", "Protected.txt")),
                "Manifest recovery does not output removed discs or the protected last disc");
            Assert(File.ReadAllBytes(Path.Combine(folder, "movie.mp4.Segment_6_of_6")).SequenceEqual(
                File.ReadAllBytes(source).Skip(80)), "Tail output preserves its original byte range");
        }
    }

    private static void CheckRecoveryValidation()
    {
        Settings full = Full();
        Settings correct = Partial(full);
        Settings wrong = Full();
        wrong.SavedDiscs[4].FileItems[0].Size = 17;
        wrong.SavedDiscs[5].FileItems[0].StartPos = 81;
        wrong.SavedDiscs[5].FileItems[0].Size = 15;
        correct.ConfigHistory.Add(new SettingsHistoryEntry { Snapshot = wrong.CreateSnapshot() });
        WriteLegacy(correct, "newer-incompatible.xml");
        Settings loaded = Settings.LoadSettings("newer-incompatible.xml");
        Assert(Resolve(loaded).Segments[5].Offset == 80,
            "Recovery rejects a newer allocation with an incompatible tail and uses the matching older snapshot");
        Settings incomplete = Partial(Full());
        incomplete.ConfigHistory.Clear();
        Settings firstHalf = Full();
        firstHalf.SavedDiscs = firstHalf.SavedDiscs.Take(3).ToList();
        Settings secondHalf = Full();
        secondHalf.SavedDiscs = secondHalf.SavedDiscs.Skip(3).Take(3).ToList();
        incomplete.ConfigHistory.Add(new SettingsHistoryEntry { Snapshot = firstHalf.CreateSnapshot() });
        incomplete.ConfigHistory.Add(new SettingsHistoryEntry { Snapshot = secondHalf.CreateSnapshot() });
        WriteLegacy(incomplete, "separate-partial-snapshots.xml");
        loaded = Settings.LoadSettings("separate-partial-snapshots.xml");
        Assert(loaded.Mp4SegmentManifests.Count == 0 && ResolutionFails(loaded),
            "Partial snapshots are not combined into an unverified complete allocation");
        Settings mismatched = Settings.LoadSettings("Settings.xml");
        mismatched.SavedDiscs[0].FileItems[0].StartPos++;
        mismatched.SavedDiscs[0].FileItems[0].Size--;
        Assert(ResolutionFails(mismatched), "A saved map cannot be used for a changed current offset or length");
        Settings renamed = Settings.LoadSettings("Settings.xml");
        renamed.SavedDiscs[0].FileItems[0].DestName = "renamed.mp4.Segment_6_of_6";
        Assert(ResolutionFails(renamed), "A saved map cannot be used for a different destination filename");
    }

    private static void CheckAllocationAndRemoval()
    {
        new Settings().SaveSettings("Settings.xml");
        using (var ui = new MainUI())
        {
            Field<ListBox>(ui, "LstFiles").Items.Add(new FileItem(source));
            Field<NumericUpDown>(ui, "NumDiscCapacity").Value = 16;
            Field<NumericUpDown>(ui, "NumDiscRedundant").Value = 0;
            Field<CheckBox>(ui, "CboxCutFile").Checked = true;
            Call(ui, "AllocateDiscMenuItem_Click", null, EventArgs.Empty);
            Settings settings = Field<Settings>(ui, "AllSettings");
            Assert(!Field<CheckBox>(ui, "CBoxGenMp4Headers").Checked && settings.Mp4SegmentManifests.Count == 1 &&
                settings.Mp4SegmentManifests[0].Segments.Count == 6,
                "Allocation captures the full map even when header generation is disabled");
            ListBox discs = Field<ListBox>(ui, "LstDiscs");
            IList removed = DiscList(discs.Items.Cast<object>().Take(5).ToArray());
            Call(ui, "LstDiscsItem_Click", new ToolStripMenuItem { Tag = removed }, EventArgs.Empty);
            Assert(discs.Items.Count == 1 && settings.Mp4SegmentManifests[0].Segments.Count == 6,
                "Removing the first five discs retains their segment information");
            Assert((bool)Call(ui, "SaveCurrentSettings", false) &&
                Settings.LoadSettings("Settings.xml").Mp4SegmentManifests[0].Segments.Count == 6,
                "Saving after removal keeps the complete map independently of current discs");
        }
    }

    private static void CheckMov()
    {
        string previousSource = source;
        File.Copy(source, "movie.mov");
        source = Path.GetFullPath("movie.mov");
        WriteLegacy(Partial(Full()), "Settings.xml");
        using (var ui = new MainUI())
        {
            Field<TextBox>(ui, "TxtOutputPath").Text = "mov-tail-output";
            RunOutput(ui, Field<ListBox>(ui, "LstDiscs").Items[0]);
            string folder = Path.Combine("mov-tail-output", "D6");
            Assert(File.Exists(Path.Combine(folder, "movie.mov.dhmp4.header")) &&
                ReadMetadata(Path.Combine(folder, "movie.mov.dhmp4.xml")).Segments.Count == 6,
                "Tail-only MOV output also restores its complete map and produces playback metadata");
        }
        source = previousSource;
    }

    private static void CheckManifestDeletion()
    {
        Settings legacy = Partial(Full());
        Settings restoredLegacy = legacy.CreateSnapshot().ToSettings();
        restoredLegacy.ConfigHistory = Settings.CloneHistory(legacy.ConfigHistory);
        Assert(restoredLegacy.SaveSettings("restored-legacy.xml") && restoredLegacy.Mp4SegmentManifests.Count == 1,
            "Restoring a legacy partial snapshot recovers its map after attaching configuration history");
        Settings settings = Full();
        Assert(settings.SaveSettings("delete-full.xml"), "Complete allocation saves before manual cleanup");
        Mp4SegmentManifest original = settings.Mp4SegmentManifests[0].Clone();
        var unused = original.Clone();
        unused.DestinationName = "unused.mp4";
        settings.Mp4SegmentManifests.Add(unused);
        settings.AddConfigHistory(settings.CreateSnapshot());
        Assert(settings.SaveSettings("Settings.xml"), "Cleanup fixture includes active and unused records and history");
        Type dialogType = typeof(MainUI).Assembly.GetType("DiscHelper.Mp4SegmentManifestDialog", true);
        using (var dialog = (Form)Activator.CreateInstance(dialogType, new object[] { settings.Mp4SegmentManifests, settings.SavedDiscs }))
        {
            ListView records = Field<ListView>(dialog, "_records");
            IntPtr recordHandle = records.Handle;
            Assert(records.Items.Count == 2 && records.Items[0].SubItems[3].Text == "6" &&
                records.Items[1].SubItems[3].Text == "未使用", "Manager distinguishes current and unused segment records");
            Call(Field<Button>(dialog, "_deleteUnused"), "OnClick", EventArgs.Empty);
            Assert(records.Items.Count == 1 && settings.Mp4SegmentManifests.Count == 2,
                "Unused cleanup is staged and cancelling leaves the original configuration untouched");
            Call(dialog, "SelectAll");
            Call(dialog, "DeleteSelected");
            Assert(records.Items.Count == 0 && (int)dialogType.GetProperty("RemovedCount").GetValue(dialog, null) == 2 &&
                !Field<Button>(dialog, "_deleteUnused").Enabled, "Multi-selection can delete all records and empty state disables cleanup");
        }
        using (var ui = new MainUI())
        {
            Button entry = Field<Button>(ui, "BtnMp4Manifests");
            Assert(ui.ClientRectangle.Contains(entry.Bounds) && !entry.Bounds.IntersectsWith(Field<TextBox>(ui, "TxtParArgument").Bounds),
                "Manager entry fits in the main window beside PAR arguments");
            using (var timer = new System.Windows.Forms.Timer { Interval = 30 })
            {
                Exception dialogFailure = null;
                timer.Tick += (sender, args) =>
                {
                    Form manager = Application.OpenForms.Cast<Form>().FirstOrDefault(form => form.GetType() == dialogType);
                    if (manager == null) return;
                    timer.Stop();
                    try
                    {
                        Field<Button>(manager, "_deleteUnused").PerformClick();
                        Field<Button>(manager, "_save").PerformClick();
                    }
                    catch (Exception ex) { dialogFailure = ex; manager.DialogResult = DialogResult.Cancel; manager.Close(); }
                };
                timer.Start();
                Call(ui, "BtnMp4Manifests_Click", null, EventArgs.Empty);
                if (dialogFailure != null) throw dialogFailure;
            }
            Settings loaded = Settings.LoadSettings("Settings.xml");
            Assert(loaded.Mp4SegmentManifests.Count == 1 && loaded.Mp4SegmentManifests[0].DestinationName == "movie.mp4" &&
                !loaded.NeedsMp4ManifestSave, "Saving from the manager persists cleanup and reopening does not recover deleted records");
            Assert(loaded.ConfigHistory.Last().Snapshot.Mp4SegmentManifests.Count == 2,
                "Manager save records the original manifest list for configuration undo");
            Settings undone = loaded.ConfigHistory.Last().Snapshot.ToSettings();
            Settings redone = loaded.CreateSnapshot().ToSettings();
            Assert(undone.Mp4SegmentManifests.Count == 2 && redone.Mp4SegmentManifests.Count == 1,
                "Undo and redo snapshots restore the respective cleanup states");
        }
        settings = Settings.LoadSettings("Settings.xml");
        SettingsSnapshot before = settings.CreateSnapshot();
        settings.Mp4SegmentManifests.Clear();
        settings.AddConfigHistory(before);
        Assert(!before.ContentEquals(settings.CreateSnapshot()) && settings.SaveSettings("deleted-active.xml"),
            "Manual deletion of an active record is a saved configuration change");
        settings = Settings.LoadSettings("deleted-active.xml");
        Assert(settings.Mp4SegmentManifests.Count == 0 && settings.Mp4SegmentManifestsInitialized &&
            settings.ConfigHistory.Any(item => item.Snapshot.Mp4SegmentManifests.Count > 0),
            "Deleted active records stay deleted even with a complete allocation and matching configuration history");
        Assert(Resolve(settings, settings.SavedDiscs.Take(6).SelectMany(disc => disc.FileItems).ToList()).Segments.Count == 6 &&
            settings.Mp4SegmentManifests.Count == 0,
            "A complete current allocation can generate playback metadata without storing a deleted record again");
        settings.SavedDiscs = settings.SavedDiscs.Skip(5).ToList();
        settings.ConfigRedoHistory.Add(new SettingsHistoryEntry { Snapshot = before });
        Assert(settings.SaveSettings("deleted-tail.xml"), "Tail-only configuration saves after active manifest deletion");
        settings = Settings.LoadSettings("deleted-tail.xml");
        Assert(settings.Mp4SegmentManifests.Count == 0 && ResolutionFails(settings),
            "An incomplete allocation does not silently recover a deleted manifest from undo or redo history");
        Assert(settings.CreateSnapshot().ContentEquals(settings.CreateSnapshot().ToSettings().CreateSnapshot()),
            "Snapshot restoration preserves an intentionally empty initialized catalog");
        settings.SavedDiscs = Full().SavedDiscs;
        typeof(Settings).GetMethod("RefreshMp4SegmentManifests", Members).Invoke(settings,
            new object[] { settings.SavedDiscs, true });
        Assert(settings.Mp4SegmentManifests.Count == 1 && settings.Mp4SegmentManifests[0].Segments.Count == 6,
            "A new complete allocation can record the deleted video's new manifest");
        Assert(File.Exists(source) && new FileInfo(source).Length == 96 && settings.SavedDiscs.Count == 7,
            "Cleanup preserves the original video and disc allocation");
    }

    private static void CheckExistingConfiguration(string path)
    {
        Settings settings = Settings.LoadSettings(path);
        var files = settings.SavedDiscs.SelectMany(disc => disc.FileItems)
            .Where(file => file.Name.EndsWith("C0505.MP4", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert(files.Count == 1 && settings.NeedsMp4ManifestSave,
            "The existing release configuration reproduces a single remaining C0505 segment and migrates in memory");
        Mp4SegmentManifest manifest = Resolve(settings, files);
        Assert(manifest.Segments.Count == 6 && manifest.Segments[5].Offset == 98412162387L &&
            manifest.Segments[5].Length == 3129450066L && manifest.OriginalLength == 101541612453L,
            "The real configuration restores all six exact C0505 ranges");
        settings.SaveSettings("migrated-release-settings.xml");
        string target = Path.GetFullPath("C0505-verified-header");
        typeof(MainUI).Assembly.GetType("DiscHelper.Mp4PlaybackPackage", true).GetMethod("Write")
            .Invoke(null, new object[] { manifest.SourcePath, Path.GetFileName(manifest.DestinationName),
                manifest.Segments, new[] { target } });
        Mp4PlaybackMetadata metadata = ReadMetadata(Path.Combine(target, "C0505.MP4.dhmp4.xml"));
        Assert(File.Exists(Path.Combine(target, "C0505.MP4.dhmp4.header")) && metadata.Segments.Count == 6 &&
            metadata.OriginalLength == manifest.OriginalLength,
            "The original C0505 video produces a header and complete metadata in the isolated test directory");
    }

    private static Mp4SegmentManifest Resolve(Settings settings, IList<PersistedFileItem> files = null)
    {
        return (Mp4SegmentManifest)typeof(MainUI).Assembly.GetType("DiscHelper.Mp4SegmentCatalog", true)
            .GetMethod("Resolve", BindingFlags.Static | BindingFlags.NonPublic)
            .Invoke(null, new object[] { files ?? settings.SavedDiscs[0].FileItems, settings.Mp4SegmentManifests });
    }

    private static bool ResolutionFails(Settings settings)
    {
        try { Resolve(settings); return false; }
        catch (TargetInvocationException ex)
        {
            return ex.InnerException is InvalidDataException && ex.InnerException.Message.Contains("MP4/MOV");
        }
    }

    private static Mp4PlaybackMetadata ReadMetadata(string path)
    {
        using (var stream = File.OpenRead(path)) return (Mp4PlaybackMetadata)new XmlSerializer(typeof(Mp4PlaybackMetadata)).Deserialize(stream);
    }

    private static IList DiscList(params object[] discs)
    {
        IList list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(
            typeof(MainUI).Assembly.GetType("DiscHelper.DiscItem", true)));
        foreach (object disc in discs) list.Add(disc);
        return list;
    }

    private static void RunOutput(MainUI ui, object disc)
    {
        IntPtr window = ui.Handle;
        IntPtr log = Field<RichTextBox>(ui, "TxtCMDOutput").Handle;
        BackgroundWorker worker = Field<BackgroundWorker>(ui, "DiscWorker");
        Exception failure = null;
        worker.RunWorkerCompleted += (sender, args) => failure = args.Error;
        Call(ui, "OutputFileDoWork", DiscList(disc));
        Stopwatch watch = Stopwatch.StartNew();
        while (worker.IsBusy && watch.ElapsedMilliseconds < 15000) { Application.DoEvents(); Thread.Sleep(10); }
        Application.DoEvents();
        if (failure != null) throw new Exception("Output failed", failure);
        Assert(!worker.IsBusy, "Tail-only output completes");
    }

    private static T Field<T>(object target, string name) { return (T)target.GetType().GetField(name, Members).GetValue(target); }
    private static object Call(object target, string method, params object[] args) { return target.GetType().GetMethod(method, Members).Invoke(target, args); }
    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception("FAIL " + message);
        passed++;
        Console.WriteLine("PASS " + message);
    }
}
