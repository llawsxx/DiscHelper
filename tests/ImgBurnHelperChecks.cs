// Build DiscHelper, then compile this check with ImgBurnWorkflow.cs, ImgBurnDialog.cs and PasteArguments.cs.
// Reference DiscHelper.exe, System.Windows.Forms.dll and System.Drawing.dll, and place the executable beside DiscHelper.exe.
// csc /nologo /out:DiscHelper\bin\Debug\ImgBurnHelperChecks.exe /r:DiscHelper\bin\Debug\DiscHelper.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll tests\ImgBurnHelperChecks.cs DiscHelper\ImgBurnWorkflow.cs DiscHelper\ImgBurnDialog.cs DiscHelper\PasteArguments.cs
// The child process in these checks only writes fake ImgBurn logs. No optical media is accessed.
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Diagnostics;
using System.Threading;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows.Forms;
using DiscHelper;

internal static class ImgBurnHelperChecks
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private const string WriteLog = "Operation Started!\r\nBuilding Image Tree...\r\nOperation Successfully Completed!\r\n" +
        "Operation Started!\r\nWriting Session 1 of 1...\r\nOperation Successfully Completed!\r\n";
    private const string VerifiedLog = WriteLog + "Operation Started!\r\nVerifying Sectors...\r\nOperation Successfully Completed!\r\n";
    private static int passed;

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Contains("/MODE")) return FakeImgBurn(args);
        string originalDirectory = Environment.CurrentDirectory;
        string scratch = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location), "..", "..", "obj",
            "imgburn-checks-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(scratch);
        Environment.CurrentDirectory = scratch;
        try
        {
            CheckArguments();
            CheckCommandTemplates();
            CheckComposedTemplateArguments();
            CheckDateSuffix();
            CheckResults();
            CheckQueue().GetAwaiter().GetResult();
            CheckProcess().GetAwaiter().GetResult();
            CheckSettings();
            CheckSourcesAndDialog();
            CheckDialogSequence();
            CheckMainIntegration();
            Console.WriteLine("Passed " + passed + " checks. Artifacts in " + scratch);
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        finally { Environment.CurrentDirectory = originalDirectory; }
    }

    private static void CheckArguments()
    {
        var job = new ImgBurnJob("Bucket 1 光盘 2", Path.GetFullPath("folder with spaces"));
        var options = new ImgBurnOptions { Drive = "d:\\", Eject = true, Verify = true };
        string args = ImgBurnProcessRunner.BuildArguments(job, options, "test.log", "test.ini");
        Assert(args.Contains("/BUILDOUTPUTMODE DEVICE") && args.Contains("/BUILDINPUTMODE STANDARD") && args.Contains("/ROOTFOLDER YES"),
            "Folder contents are burnt directly to the selected device");
        Assert(args.Contains("/START /WAITFORMEDIA /CLOSE") && args.Contains("/DEST D:"), "ImgBurn waits for inserted media and closes when done");
        Assert(args.Contains("/EJECT YES") && args.Contains("/VERIFY YES"), "Eject and verification options are enabled explicitly");
        Assert(args.Contains("/FILESYSTEM UDF /UDFREVISION 2.50") && args.Contains("/VOLUMELABEL \"Bucket 1 光盘 2\""),
            "UDF supports large segments and uses the full disc name as label");
        Assert(args.Contains("/INCLUDEHIDDENFILES YES") && args.Contains("/INCLUDESYSTEMFILES YES") && args.Contains("/RECURSESUBDIRECTORIES YES"),
            "Hidden files, system files and nested folders are included");
        Assert(args.Contains("/DELETESOURCE NO") && args.Contains("/TESTMODE NO") && args.Contains("/SETTINGS") && args.Contains("/NOSAVESETTINGS") &&
            !args.Contains("/ERASE") && !args.Contains("/SHUTDOWN"), "Each task isolates ImgBurn settings and retains its sources");
        options.Eject = options.Verify = false;
        string disabled = ImgBurnProcessRunner.BuildArguments(job, options, "test.log", "test.ini");
        Assert(disabled.Contains("/EJECT NO") && disabled.Contains("/VERIFY NO"), "Both optional completion actions can be disabled");
        options.Drive = null;
        string preview = ImgBurnProcessRunner.BuildArguments(job, options, "test.log", "test.ini", allowMissingDrive: true);
        Assert(preview.Contains("/DEST {Drive}") && !preview.Contains("{DiscName}") && !preview.Contains("{SourceFolder}"),
            "Without a drive the preview retains only the drive placeholder");
        ExpectError(() => ImgBurnProcessRunner.BuildArguments(job, options, "test.log", "test.ini"),
            "Execution arguments still require a selected drive");
        options.Drive = "C:\\not-a-drive";
        ExpectError(() => ImgBurnProcessRunner.BuildArguments(job, options, "test.log", "test.ini"), "Invalid destination is rejected");
        ExpectError(() => ImgBurnProcessRunner.BuildArguments(job, options, "test.log", "test.ini", allowMissingDrive: true),
            "Preview mode still rejects malformed drive letters");
    }

    private static void CheckCommandTemplates()
    {
        var job = new ImgBurnJob("光盘 {Verify} 2", Path.GetFullPath("folder with spaces"));
        var options = new ImgBurnOptions { ExecutablePath = Assembly.GetExecutingAssembly().Location, Drive = "E:", Eject = true, Verify = true,
            ArgumentTemplate = "/SRC \"{SourceFolder}\" /DEST {Drive} /VOLUMELABEL \"{DiscName}\" /FILESYSTEM \"ISO9660 + UDF\" /SPEED 4x /VERIFY NO /EJECT {Eject} /LOG {LogPath}" };
        string args = ImgBurnProcessRunner.BuildArguments(job, options, "quoted log.log", "test.ini");
        string[] parsed = ImgBurnProcessRunner.ParseArguments(args);
        Func<string, string> value = key => parsed[Array.IndexOf(parsed, key) + 1];
        Assert(value("/SRC") == Path.GetFullPath(job.SourceFolder) + "\\" && value("/VOLUMELABEL") == job.Name,
            "Quoted placeholders preserve spaces, trailing slashes and literal braces in names");
        Assert(value("/FILESYSTEM") == "ISO9660 + UDF" && value("/SPEED") == "4x", "Edited parameters reach the final command unchanged");
        Assert(value("/VERIFY") == "NO" && value("/EJECT") == "YES", "Literal overrides and option placeholders can be combined");
        var runner = new ImgBurnProcessRunner("template-logs");
        ImgBurnCommand command = runner.PrepareCommand(job, options);
        Assert(!command.Verify && command.Arguments == ImgBurnProcessRunner.BuildArguments(job, options,
            Path.Combine(command.WorkingDirectory, "ImgBurn.log"), Path.Combine(command.WorkingDirectory, "ImgBurn.ini")),
            "Prepared execution uses the edited arguments and actual verification flag");
        options.ArgumentTemplate = "/VERIFY NO /LOG custom.log";
        command = runner.PrepareCommand(job, options);
        Assert(command.LogPath == Path.Combine(command.WorkingDirectory, "custom.log"), "Custom relative log path is resolved against the task directory");
        options.ArgumentTemplate = "";
        ExpectError(() => runner.PrepareCommand(job, options), "An empty edit does not silently restore hidden default arguments");
    }

    private static void CheckComposedTemplateArguments()
    {
        var job = new ImgBurnJob("Disc with spaces {Verify}", Path.GetFullPath("folder with spaces"), new DateTime(2026, 12, 24, 16, 37, 15));
        var options = new ImgBurnOptions { Drive = "D:", Verify = true, Eject = false };
        string source = Path.GetFullPath(job.SourceFolder) + "\\";
        Action<string, string[], string> check = (template, expected, message) =>
        {
            options.ArgumentTemplate = template;
            string arguments = ImgBurnProcessRunner.BuildArguments(job, options, "test.log", "test.ini", allowMissingDrive: true);
            Assert(ImgBurnProcessRunner.ParseArguments(arguments).SequenceEqual(expected), message);
        };
        check("/VOLUMELABEL \"{DiscName}_backup\"", new[] { "/VOLUMELABEL", job.Name + "_backup" },
            "A quoted name with a suffix remains one argument when its value contains spaces");
        check("/VOLUMELABEL {DiscName}_backup", new[] { "/VOLUMELABEL", job.Name + "_backup" },
            "An unquoted placeholder with a suffix is quoted as one complete argument");
        check("/VOLUMELABEL \"copy_{DiscName}_{Verify}_{Eject}\"", new[] { "/VOLUMELABEL", "copy_" + job.Name + "_YES_NO" },
            "Multiple variables in an argument expand once and preserve braces inside inserted values");
        check("/VOLUMELABEL \"{DiscName}_{DiscName}\"", new[] { "/VOLUMELABEL", job.Name + "_" + job.Name },
            "Repeated variables preserve the complete name each time");
        check("/VOLUMELABEL \"{discname}_{Unknown}\"", new[] { "/VOLUMELABEL", job.Name + "_{Unknown}" },
            "Variable names remain case insensitive and unknown variables remain literal");
        check("/SRC \"{SourceFolder}sub folder\" /LOG \"{SourceFolder}logs\\{DiscName}.log\"",
            new[] { "/SRC", source + "sub folder", "/LOG", source + "logs\\" + job.Name + ".log" },
            "Path variables can be combined with literal folders and other variables");
        check("/SRC \"{SourceFolder}\" /LOG \"{LogPath}\" /SETTINGS \"{SettingsPath}\"",
            new[] { "/SRC", source, "/LOG", Path.GetFullPath("test.log"), "/SETTINGS", Path.GetFullPath("test.ini") },
            "Whole path variables retain their trailing backslashes");
        check("/FILESYSTEM \"ISO9660 + UDF\" /COMMENT \"literal \\\"quote\\\"\" /EMPTY \"\" /ROOT \"C:\\folder with spaces\\\\\"",
            new[] { "/FILESYSTEM", "ISO9660 + UDF", "/COMMENT", "literal \"quote\"", "/EMPTY", "", "/ROOT", "C:\\folder with spaces\\" },
            "Literal arguments retain spaces, embedded quotes, empty values and trailing backslashes");
        check("/SRC \"{SourceFolder}\"\r\n/DEST {Drive}\n/VERIFY {Verify}", new[] { "/SRC", source, "/DEST", "D:", "/VERIFY", "YES" },
            "Multiline templates preserve argument boundaries");
        options.Drive = null;
        check("/DEST \"{Drive}\" /VOLUMELABEL \"{DiscName}_backup\"", new[] { "/DEST", "{Drive}", "/VOLUMELABEL", job.Name + "_backup" },
            "Composed labels still expand when previewing without a drive");
        options.AppendTimestamp = true;
        check("/VOLUMELABEL \"{DiscName}_backup\"", new[] { "/VOLUMELABEL", job.Name + "_20261224_163715_backup" },
            "The date suffix combines correctly with a custom literal suffix");
        var quotedJob = new ImgBurnJob("Disc \"quoted\" {Verify}", job.SourceFolder);
        options.ArgumentTemplate = "/VOLUMELABEL \"{DiscName}_backup\"";
        Assert(ImgBurnProcessRunner.ParseArguments(ImgBurnProcessRunner.BuildArguments(quotedJob, options, "test.log", "test.ini", allowMissingDrive: true))[1]
            == quotedJob.GetDiscName(true) + "_backup", "Embedded quotes in replacement values survive command-line escaping");
    }

    private static void CheckDateSuffix()
    {
        var timestamp = new DateTime(2026, 12, 24, 16, 37, 15);
        var job = new ImgBurnJob("Bucket_1_Disc_5", Path.GetFullPath("folder with spaces"), timestamp);
        var options = new ImgBurnOptions { Drive = "D:", AppendTimestamp = true };
        string originalSource = job.SourceFolder;
        var originalCulture = Thread.CurrentThread.CurrentCulture;
        string args;
        try
        {
            Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("th-TH");
            args = ImgBurnProcessRunner.BuildArguments(job, options, "test.log", "test.ini");
        }
        finally { Thread.CurrentThread.CurrentCulture = originalCulture; }
        string[] parsed = ImgBurnProcessRunner.ParseArguments(args);
        Assert(parsed[Array.IndexOf(parsed, "/VOLUMELABEL") + 1] == "Bucket_1_Disc_5_20261224_163715",
            "Timestamp suffix uses the requested Gregorian local date and time format");
        Assert(job.Name == "Bucket_1_Disc_5" && job.SourceFolder == originalSource &&
            parsed[Array.IndexOf(parsed, "/SRC") + 1] == originalSource + "\\",
            "Timestamped labels preserve the original name and source folder");
        Assert(ImgBurnProcessRunner.BuildArguments(job, options, "test.log", "test.ini") == args,
            "Repeated previews and retries retain the same timestamp");
        options.AppendTimestamp = false;
        Assert(job.GetDiscName(false) == job.Name && !ImgBurnProcessRunner.BuildArguments(job, options, "test.log", "test.ini").Contains("20261224"),
            "Disabling the suffix restores the original label");
        options.AppendTimestamp = true;
        ImgBurnProcessRunner.BuildArguments(new ImgBurnJob(new string('A', 110), originalSource, timestamp), options, "test.log", "test.ini");
        ExpectError(() => ImgBurnProcessRunner.BuildArguments(new ImgBurnJob(new string('A', 111), originalSource, timestamp), options, "test.log", "test.ini"),
            "UDF label length validation includes the timestamp suffix");
        ExpectError(() => ImgBurnProcessRunner.BuildArguments(new ImgBurnJob("", originalSource, timestamp), options, "test.log", "test.ini"),
            "A timestamp cannot hide an empty original disc name");
    }

    private static void CheckResults()
    {
        Assert(ImgBurnProcessRunner.InterpretResult(0, WriteLog, false, "write.log").Succeeded, "Successful write log completes an unverified task");
        Assert(ImgBurnProcessRunner.InterpretResult(0, VerifiedLog, true, "verify.log").Succeeded, "Successful write and verify complete a verified task");
        Assert(!ImgBurnProcessRunner.InterpretResult(0, WriteLog, true, "verify.log").Succeeded, "Missing verification does not advance the queue");
        Assert(!ImgBurnProcessRunner.InterpretResult(0, "Operation Started!\r\nBuilding Image Tree...\r\nOperation Successfully Completed!", false, "build.log").Succeeded,
            "Successful filesystem preparation alone does not count as a burnt disc");
        Assert(!ImgBurnProcessRunner.InterpretResult(0, "", false, "empty.log").Succeeded, "Closing ImgBurn before writing does not count as success");
        Assert(!ImgBurnProcessRunner.InterpretResult(0, "Writing Session 1 of 1...\r\nOperation Failed!\r\nOperation Started!\r\nOperation Successfully Completed!", false, "bad.log").Succeeded,
            "A later unrelated operation cannot complete a failed write");
        for (int code = 1; code <= 5; code++)
            Assert(!ImgBurnProcessRunner.InterpretResult(code, VerifiedLog, true, "failed.log").Succeeded, "ImgBurn exit code " + code + " pauses the queue");
    }

    private static async Task CheckQueue()
    {
        var one = new ImgBurnJob("Disc_1", "one");
        var two = new ImgBurnJob("Disc_2", "two");
        var runner = new ControlledRunner();
        var queue = new ImgBurnQueue(new[] { one, two }, runner);
        var options = new ImgBurnOptions();
        Assert(ReferenceEquals(queue.Current, one) && !queue.IsBurning, "Queue initially prompts for the first selected disc");
        Task<ImgBurnResult> burning = queue.BurnCurrentAsync(options);
        Assert(queue.IsBurning && one.State == ImgBurnJobState.Burning && runner.Calls == 1, "Only the current disc starts");
        bool duplicateRejected = false;
        try { await queue.BurnCurrentAsync(options); } catch (InvalidOperationException) { duplicateRejected = true; }
        Assert(duplicateRejected && runner.Calls == 1, "Concurrent start cannot launch a second writer");
        runner.Pending.SetResult(new ImgBurnResult(false, "cancelled"));
        await burning;
        Assert(!queue.IsBurning && one.State == ImgBurnJobState.Failed && ReferenceEquals(queue.Current, one), "Failure keeps the current disc available for retry");
        burning = queue.BurnCurrentAsync(options);
        runner.Pending.SetResult(new ImgBurnResult(true, "done"));
        await burning;
        Assert(ReferenceEquals(queue.Current, two) && queue.CompletedCount == 1 && one.State == ImgBurnJobState.Completed,
            "Successful retry advances exactly one disc");
        Assert(runner.Calls == 2 && two.State == ImgBurnJobState.Pending, "Next disc remains pending until another start request");
        burning = queue.BurnCurrentAsync(options);
        runner.Pending.SetException(new IOException("drive disconnected"));
        ImgBurnResult failure = await burning;
        Assert(!failure.Succeeded && !queue.IsBurning && ReferenceEquals(queue.Current, two), "Launch or drive errors preserve the pending task");
        burning = queue.BurnCurrentAsync(options);
        runner.Pending.SetResult(new ImgBurnResult(true, "done"));
        await burning;
        Assert(queue.Current == null && queue.CompletedCount == 2, "Queue finishes after all selected discs succeed");
    }

    private static async Task CheckProcess()
    {
        string source = Path.GetFullPath("source folder");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "payload.bin"), "source remains intact");
        var job = new ImgBurnJob("Disc with spaces", source);
        var options = new ImgBurnOptions { ExecutablePath = Assembly.GetExecutingAssembly().Location, Drive = "D:", Eject = true, Verify = true };
        var runner = new ImgBurnProcessRunner("logs");
        options.Drive = null;
        ImgBurnCommand preview = runner.PrepareCommand(job, options, allowMissingDrive: true);
        options.PreparedCommand = preview;
        bool noDriveRejected = false;
        try { await runner.RunAsync(job, options); } catch (InvalidOperationException) { noDriveRejected = true; }
        Assert(noDriveRejected && !Directory.Exists(preview.WorkingDirectory),
            "A prepared preview without a drive cannot start a process or create a burn session");
        options.Drive = "D:";
        options.PreparedCommand = null;
        ImgBurnResult result = await runner.RunAsync(job, options);
        Assert(result.Succeeded && File.Exists(result.LogPath), "Process runner passes quoted paths correctly and reads its own task log");
        Assert(File.Exists(Path.Combine(source, "payload.bin")), "Process integration keeps the source file intact");
        string firstLog = result.LogPath;
        options.Verify = false;
        result = await runner.RunAsync(job, options);
        Assert(result.Succeeded && result.LogPath != firstLog, "Each attempt receives a new log so previous success cannot be reused");
        options.Verify = true;
        options.ArgumentTemplate = ImgBurnProcessRunner.DefaultArgumentTemplate.Replace("/VERIFY {Verify}", "/VERIFY NO")
            .Replace("/VOLUMELABEL {DiscName}", "/VOLUMELABEL \"{DiscName}_backup\"") + " /SPEED 4x";
        ImgBurnCommand prepared = runner.PrepareCommand(job, options);
        options.PreparedCommand = prepared;
        result = await runner.RunAsync(job, options);
        string[] received = File.ReadAllLines(Path.Combine(prepared.WorkingDirectory, "received-args.txt"));
        Assert(result.Succeeded && !prepared.Verify, "Runner honors a manual VERIFY NO override despite a checked verification option");
        Assert(received[Array.IndexOf(received, "/VOLUMELABEL") + 1] == "Disc with spaces_backup",
            "A composed label reaches the child process as one complete argument");
        Assert(received.SequenceEqual(ImgBurnProcessRunner.ParseArguments(prepared.Arguments)) && job.ExecutedCommand == prepared.CommandLine,
            "The displayed prepared command exactly matches the child process arguments");
        Assert(File.ReadAllText(Path.Combine(prepared.WorkingDirectory, "Command.txt")) == prepared.CommandLine,
            "Each execution records the complete command beside its log");
        string staleLog = Path.GetFullPath("stale-custom.log");
        File.WriteAllText(staleLog, VerifiedLog);
        var noWriteJob = new ImgBurnJob("NoWrite", source);
        options.ArgumentTemplate = ImgBurnProcessRunner.DefaultArgumentTemplate.Replace("/LOG {LogPath}", "/LOG \"" + staleLog + "\"");
        options.PreparedCommand = null;
        result = await runner.RunAsync(noWriteJob, options);
        Assert(!result.Succeeded, "Reusing an unchanged custom log cannot report a new burn as successful");
        job.SourceFolder = Path.GetFullPath("missing folder");
        bool missingRejected = false;
        try { await runner.RunAsync(job, options); } catch (DirectoryNotFoundException) { missingRejected = true; }
        Assert(missingRejected, "Missing mounted or output folders stop before process launch");
    }

    private static void CheckSettings()
    {
        var settings = new Settings();
        SettingsSnapshot before = settings.CreateSnapshot();
        settings.ImgBurnExePath = "ImgBurn-custom.exe";
        settings.ImgBurnDrive = "E:";
        settings.ImgBurnAppendTimestamp = true;
        settings.ImgBurnArgumentTemplate = ImgBurnProcessRunner.DefaultArgumentTemplate + " /SPEED 4x";
        settings.ImgBurnAutoStart = settings.ImgBurnEject = settings.ImgBurnVerify = false;
        SettingsSnapshot after = settings.CreateSnapshot();
        Assert(!before.ContentEquals(after), "Changing helper options changes configuration snapshots");
        Settings restored = after.ToSettings();
        Assert(restored.ImgBurnExePath == settings.ImgBurnExePath && restored.ImgBurnDrive == "E:" && restored.ImgBurnAppendTimestamp &&
            !restored.ImgBurnAutoStart && !restored.ImgBurnEject && !restored.ImgBurnVerify, "Configuration restore retains all helper settings");
        settings.AddConfigHistory(before);
        settings.ConfigRedoHistory.Add(new SettingsHistoryEntry { Snapshot = after });
        Assert(settings.SaveSettings("helper-settings.xml"), "Helper settings serialize");
        restored = Settings.LoadSettings("helper-settings.xml");
        Assert(restored.ImgBurnArgumentTemplate == settings.ImgBurnArgumentTemplate && after.ToSettings().ImgBurnArgumentTemplate == settings.ImgBurnArgumentTemplate,
            "Custom command templates survive XML and snapshot restoration");
        Assert(restored.ImgBurnAppendTimestamp && after.ToSettings().ImgBurnAppendTimestamp,
            "Timestamp option survives XML and snapshot restoration");
        var timestampOnly = new Settings();
        SettingsSnapshot withoutTimestamp = timestampOnly.CreateSnapshot();
        timestampOnly.ImgBurnAppendTimestamp = true;
        Assert(!withoutTimestamp.ContentEquals(timestampOnly.CreateSnapshot()), "Timestamp option participates in configuration history");
        var templateOnly = new Settings();
        SettingsSnapshot unchanged = templateOnly.CreateSnapshot();
        templateOnly.ImgBurnArgumentTemplate = "/SPEED 2x";
        Assert(!unchanged.ContentEquals(templateOnly.CreateSnapshot()), "Changing only the command template counts as a configuration edit");
        Assert(!restored.ImgBurnAutoStart && restored.ConfigHistory[0].Snapshot.ImgBurnAutoStart && !restored.ConfigRedoHistory[0].Snapshot.ImgBurnAutoStart,
            "XML retains current options and undo/redo history");
        File.WriteAllText("old-settings.xml", "<Settings />");
        restored = Settings.LoadSettings("old-settings.xml");
        Assert(restored.ImgBurnAutoStart && restored.ImgBurnEject && restored.ImgBurnVerify && !restored.ImgBurnAppendTimestamp, "Old configurations receive documented helper defaults");
    }

    private static void CheckSourcesAndDialog()
    {
        string resolved = ImgBurnDialog.ResolveSourceFolder("Z:", "Disc_1");
        Assert(resolved == "Z:\\Disc_1", "Bare virtual drive letter resolves to its root");
        ExpectError(() => ImgBurnDialog.ResolveSourceFolder("root", "..\\outside"), "Source folder cannot escape the chosen root");
        var settings = new Settings();
        using (var dialog = new ImgBurnDialog(new[] { "Disc_1", "Disc_2" }, settings, null, "DISC"))
        {
            Assert(Field<ListView>(dialog, "_jobs").CheckedItems.Count == 2, "Helper initially queues all eligible discs in their original order");
            Assert(!Field<CheckBox>(dialog, "_useVirtualDisk").Enabled && Field<TextBox>(dialog, "_sourceRoot").Text == "DISC",
                "Without a mounted virtual disk the helper uses the output folder");
            Field<TextBox>(dialog, "_executable").Text = Assembly.GetExecutingAssembly().Location;
            ComboBox drives = Field<ComboBox>(dialog, "_drive");
            drives.Items.Clear();
            Invoke(dialog, "UpdateState");
            TextBox preview = Field<TextBox>(dialog, "_finalCommand");
            Assert(preview.Text.Contains("/DEST {Drive}") && preview.Text.Contains("Disc_1") && Field<Button>(dialog, "_copyCommand").Enabled,
                "Without any burner the dialog generates a copyable command with a drive placeholder");
            Invoke(dialog, "StartQueue_Click", null, EventArgs.Empty);
            Assert(Field<ImgBurnQueue>(dialog, "_queue") == null,
                "Starting without a selected drive cannot arm or launch a burn");
            drives.Items.Add("D:");
            drives.SelectedItem = "D:";
            Assert(preview.Text.Contains("/DEST D:") && !preview.Text.Contains("{Drive}"),
                "Selecting a burner replaces the preview placeholder immediately");
            drives.SelectedIndex = -1;
            drives.Items.Clear();
            Assert(preview.Text.Contains("/DEST {Drive}") && Field<Button>(dialog, "_copyCommand").Enabled,
                "Removing the selected drive restores the copyable placeholder preview");
            Field<CheckBox>(dialog, "_appendTimestamp").Checked = true;
            Assert(preview.Text.Contains("Disc_1_") && preview.Text.Contains("/DEST {Drive}"),
                "Date suffix preview works without a burner");
            Assert(Field<ListView>(dialog, "_jobs").Items[0].Text.StartsWith("Disc_1_") &&
                Field<TextBox>(dialog, "_sourceRoot").Text == "DISC", "Timestamp option updates the displayed names while preserving the source root");
            Field<CheckBox>(dialog, "_autoStart").Checked = false;
            Field<CheckBox>(dialog, "_eject").Checked = false;
            dialog.GetType().GetMethod("SaveOptions", Members).Invoke(dialog, null);
            Assert(!settings.ImgBurnAutoStart && !settings.ImgBurnEject && settings.ImgBurnAppendTimestamp, "Manual-start and eject selections are captured for normal settings save");
            Field<TextBox>(dialog, "_argumentTemplate").Text = "/SPEED 4x";
            Invoke(dialog, "SaveOptions");
            Assert(settings.ImgBurnArgumentTemplate == "/SPEED 4x", "The edited command template is captured for normal settings save");
            typeof(Button).GetMethod("OnClick", Members).Invoke(Field<Button>(dialog, "_resetCommand"), new object[] { EventArgs.Empty });
            Assert(Field<TextBox>(dialog, "_argumentTemplate").Text == ImgBurnProcessRunner.DefaultArgumentTemplate, "Restore-default resets the editable command");
        }
    }

    private static void CheckDialogSequence()
    {
        using (ImgBurnDialog dialog = CreateRunnableDialog("auto", true, "Auto_1", "Auto_2"))
        {
            Invoke(dialog, "StartQueue_Click", null, EventArgs.Empty);
            PumpUntil(() => !Field<bool>(dialog, "_loopRunning"));
            ImgBurnQueue queue = Field<ImgBurnQueue>(dialog, "_queue");
            Assert(queue.CompletedCount == 2 && queue.Current == null, "Automatic mode advances through every successful disc");
            Assert(Field<Label>(dialog, "_nextDisc").Text.Contains("全部完成"), "Automatic completion replaces the next-disc prompt");
        }
        using (ImgBurnDialog dialog = CreateRunnableDialog("manual", false, "Manual_1", "Manual_2"))
        {
            Field<CheckBox>(dialog, "_appendTimestamp").Checked = true;
            Invoke(dialog, "StartQueue_Click", null, EventArgs.Empty);
            ImgBurnQueue queue = Field<ImgBurnQueue>(dialog, "_queue");
            Assert(queue != null && !queue.IsBurning && queue.CompletedCount == 0, "Manual mode arms the queue without starting ImgBurn");
            Assert(!Field<CheckBox>(dialog, "_appendTimestamp").Enabled, "Starting the queue locks the selected naming format");
            Assert(Field<TextBox>(dialog, "_finalCommand").Text.Contains("Manual_1_"), "Timestamp is included in the prepared command");
            TextBox editor = Field<TextBox>(dialog, "_argumentTemplate");
            editor.Text += " /SPEED 4x";
            string displayed = Field<TextBox>(dialog, "_finalCommand").Text;
            Assert(displayed.Contains("/SPEED 4x") && displayed.Contains("Manual_1"), "Command edits refresh the expanded current-disc preview immediately");
            string stablePreview = Field<TextBox>(dialog, "_finalCommand").Text;
            Invoke(dialog, "UpdateState");
            Assert(Field<TextBox>(dialog, "_finalCommand").Text == stablePreview, "Refreshing the UI preserves the displayed attempt paths");
            Task first = (Task)Invoke(dialog, "BurnNextAsync");
            PumpUntil(() => first.IsCompleted);
            first.GetAwaiter().GetResult();
            Assert(queue.Jobs[0].ExecutedCommand == displayed, "Manual execution uses the exact command visible before starting");
            Assert(Field<TextBox>(dialog, "_finalCommand").Text.Contains("Manual_2"), "Final command preview advances to the next disc");
            Assert(queue.CompletedCount == 1 && queue.Current.Name == "Manual_2" && !queue.IsBurning,
                "Manual mode stops after one disc and prompts for the next name");
            Assert(Field<Label>(dialog, "_nextDisc").Text.Contains("Manual_2") && dialog.Text.Contains("Manual_2"), "Next-disc prompt and window title follow the queue position");
            Task second = (Task)Invoke(dialog, "BurnNextAsync");
            PumpUntil(() => second.IsCompleted);
            second.GetAwaiter().GetResult();
            Assert(queue.CompletedCount == 2, "A second manual request completes the remaining disc");
        }
        using (ImgBurnDialog dialog = CreateRunnableDialog("pause", true, "Pause_1", "Pause_2"))
        {
            Invoke(dialog, "StartQueue_Click", null, EventArgs.Empty);
            ImgBurnQueue queue = Field<ImgBurnQueue>(dialog, "_queue");
            Assert(queue.IsBurning, "Pause scenario starts the current task");
            Assert(Field<TextBox>(dialog, "_argumentTemplate").ReadOnly && !Field<Button>(dialog, "_resetCommand").Enabled,
                "The current command remains fixed while ImgBurn is running");
            typeof(Button).GetMethod("OnClick", Members).Invoke(Field<Button>(dialog, "_pause"), new object[] { EventArgs.Empty });
            var closing = new FormClosingEventArgs(CloseReason.UserClosing, false);
            Invoke(dialog, "Dialog_FormClosing", null, closing);
            Assert(closing.Cancel && queue.IsBurning, "Closing the helper preserves an active ImgBurn process and its source lifetime");
            PumpUntil(() => !Field<bool>(dialog, "_loopRunning"));
            Assert(queue.CompletedCount == 1 && queue.Current.Name == "Pause_2" && !Field<bool>(dialog, "_armed"),
                "Pausing finishes the current disc and leaves the next one pending");
        }
    }

    private static ImgBurnDialog CreateRunnableDialog(string folder, bool automatic, params string[] names)
    {
        string root = Path.GetFullPath(folder);
        foreach (string name in names)
        {
            Directory.CreateDirectory(Path.Combine(root, name));
            File.WriteAllText(Path.Combine(root, name, "payload.bin"), "payload");
        }
        var settings = new Settings { ImgBurnExePath = Assembly.GetExecutingAssembly().Location, ImgBurnAutoStart = automatic };
        var dialog = new ImgBurnDialog(names, settings, null, root);
        ComboBox drive = Field<ComboBox>(dialog, "_drive");
        if (!drive.Items.Contains("D:")) drive.Items.Add("D:");
        drive.SelectedItem = "D:";
        return dialog;
    }

    private static void PumpUntil(Func<bool> completed)
    {
        Stopwatch timer = Stopwatch.StartNew();
        while (!completed() && timer.ElapsedMilliseconds < 10000) { Application.DoEvents(); Thread.Sleep(10); }
        if (!completed()) throw new TimeoutException("The helper did not finish the fake task.");
        Application.DoEvents();
    }

    private static object Invoke(object target, string method, params object[] args)
    {
        return target.GetType().GetMethod(method, Members).Invoke(target, args);
    }

    private static void CheckMainIntegration()
    {
        new Settings().SaveSettings("Settings.xml");
        using (var ui = new MainUI())
        {
            Type discType = typeof(MainUI).Assembly.GetType("DiscHelper.DiscItem", true);
            object first = Activator.CreateInstance(discType, new object[] { "First", 1000L });
            object last = Activator.CreateInstance(discType, new object[] { "Last", 1000L });
            object invalid = Activator.CreateInstance(discType, new object[] { "Invalid", 1000L });
            object empty = Activator.CreateInstance(discType, new object[] { "Empty", 1000L });
            foreach (object disc in new[] { first, last, invalid })
                discType.GetMethod("AddFileItem").Invoke(disc, new object[] { new FileItem { Name = "source", DestName = "file", Size = 10 } });
            discType.GetField("IsAvailable").SetValue(invalid, false);
            Field<ListBox>(ui, "LstDiscs").Items.AddRange(new[] { first, last, invalid });
            Field<CheckBox>(ui, "CBoxSkipLastDisc").Checked = true;
            IList eligible = (IList)ui.GetType().GetMethod("GetImgBurnDiscs", Members).Invoke(ui, new object[] { null });
            Assert(eligible.Count == 1 && ReferenceEquals(eligible[0], first), "Main helper excludes the protected global last disc and invalid entries");
            Field<CheckBox>(ui, "CBoxSkipLastDisc").Checked = false;
            Field<ListBox>(ui, "LstDiscs").Items.Add(empty);
            eligible = (IList)ui.GetType().GetMethod("GetImgBurnDiscs", Members).Invoke(ui, new object[] { null });
            Assert(eligible.Count == 2 && ReferenceEquals(eligible[1], last), "Disabling protection includes the last populated disc while skipping empty discs");
        }
    }

    private static int FakeImgBurn(string[] args)
    {
        Func<string, string> value = key => args[Array.IndexOf(args, key) + 1];
        if (value("/BUILDOUTPUTMODE") != "DEVICE" || value("/ROOTFOLDER") != "YES" ||
            value("/DELETESOURCE") != "NO" || !Directory.Exists(value("/SRC"))) return 99;
        File.WriteAllLines(Path.Combine(Environment.CurrentDirectory, "received-args.txt"), args);
        if (value("/VOLUMELABEL") == "NoWrite") return 0;
        if (value("/VOLUMELABEL").StartsWith("Pause_", StringComparison.Ordinal)) Thread.Sleep(250);
        File.WriteAllText(value("/LOG"), value("/VERIFY") == "YES" ? VerifiedLog : WriteLog);
        return 0;
    }

    private sealed class ControlledRunner : IImgBurnRunner
    {
        public int Calls;
        public TaskCompletionSource<ImgBurnResult> Pending;
        public Task<ImgBurnResult> RunAsync(ImgBurnJob job, ImgBurnOptions options)
        {
            Calls++;
            Pending = new TaskCompletionSource<ImgBurnResult>();
            return Pending.Task;
        }
    }

    private static T Field<T>(object target, string name) { return (T)target.GetType().GetField(name, Members).GetValue(target); }
    private static void ExpectError(Action action, string message)
    {
        bool threw = false;
        try { action(); } catch (InvalidOperationException) { threw = true; }
        Assert(threw, message);
    }
    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        passed++;
        Console.WriteLine("PASS " + message);
    }
}
