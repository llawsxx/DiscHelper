// Run these commands in a Visual Studio Developer PowerShell from the repository root.
// msbuild DiscHelper\DiscHelper.csproj /t:Build /p:Configuration=Debug
// csc /nologo /out:DiscHelper\bin\Debug\LastDiscProtectionChecks.exe /r:DiscHelper\bin\Debug\DiscHelper.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll tests\LastDiscProtectionChecks.cs
// .\DiscHelper\bin\Debug\LastDiscProtectionChecks.exe
// Add --interactive to exercise modal messages on an interactive Windows desktop.
// PAR2 process calls use this check executable as a stand-in for MultiPar.
using System;
using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using DiscHelper;

internal static class LastDiscProtectionChecks
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly Type DiscType = typeof(MainUI).Assembly.GetType("DiscHelper.DiscItem", true);
    private static int passed;
    private static bool interactive;

    private delegate IntPtr WindowHook(int code, IntPtr window, IntPtr data);
    [DllImport("user32.dll")]
    private static extern IntPtr SetWindowsHookEx(int kind, WindowHook hook, IntPtr module, uint thread);
    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr window, IntPtr data);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [STAThread]
    private static int Main(string[] args)
    {
        // Stand in for the PAR2 process so checks do not require MultiPar.
        if (args.Length > 0 && args[0] == "create")
        {
            File.WriteAllText(args.First(arg => arg.EndsWith(".par2", StringComparison.OrdinalIgnoreCase)), "parity check");
            return 0;
        }
        interactive = args.Contains("--interactive");
        string previousDirectory = Environment.CurrentDirectory;
        string scratch = Path.Combine(Path.GetDirectoryName(typeof(MainUI).Assembly.Location), "..", "..", "obj",
            "last-disc-checks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        Environment.CurrentDirectory = Path.GetFullPath(scratch);
        try
        {
            CheckSettings();
            using (MainUI ui = new MainUI())
            {
                CheckBox skip = Field<CheckBox>(ui, "CBoxSkipLastDisc");
                ListBox discs = Field<ListBox>(ui, "LstDiscs");
                ListBox files = Field<ListBox>(ui, "LstFiles");
                Field<NumericUpDown>(ui, "NumDiscCapacity").Value = 1000;
                Field<NumericUpDown>(ui, "NumDiscRedundant").Value = 0;
                Field<CheckBox>(ui, "CboxCutFile").Checked = true;
                Field<TextBox>(ui, "TxtDiscNamePattern").Text = "Test_Disc_{1}";
                skip.Checked = true;
                Assert(Call(ui, "GetProtectedLastDisc") == null, "Empty allocation has no protected disc");

                string source = WriteSource("movie.bin", 1000);
                FileItem head = Segment(source, "movie.bin.Segment_1_of_2", 0, 400, 7);
                FileItem tail = Segment(source, "movie.bin.Segment_2_of_2", 400, 600, 7);
                object first = NewDisc("Test_Disc_1", head);
                object last = NewDisc("Test_Disc_2", tail);
                object invalid = NewDisc("[INVALID DISC]");
                Set(invalid, "IsAvailable", false);
                discs.Items.AddRange(new[] { first, last, invalid });
                discs.SelectedItem = first;
                Assert(ReferenceEquals(Call(ui, "GetProtectedLastDisc"), last), "Protection ignores selection and trailing invalid disc");

                Assert((bool)Call(ui, "IsProtectedDisc", last) && !(bool)Call(ui, "IsProtectedDisc", first) &&
                    !(bool)Call(ui, "IsProtectedDisc", invalid), "Only the global last valid disc is protected");
                if (interactive)
                {
                    ToolStripMenuItem delete = Tagged(DiscList(first, last));
                    ExpectMessage(() => Call(ui, "LstDiscsItem_Click", delete, EventArgs.Empty));
                    Assert(discs.Items.Count == 3, "Mixed deletion preserves the whole selection when it contains the protected disc");
                    discs.SelectedItem = last;
                    ToolStripMenuItem removeFile = Tagged(new System.Collections.Generic.List<int> { 0 });
                    ExpectMessage(() => Call(ui, "LstDiscFilesDeleteItem_Click", removeFile, EventArgs.Empty));
                    ExpectMessage(() => Call(ui, "LstDiscFilesMove_Click", null, EventArgs.Empty));
                    Assert(DiscFiles(last).Count == 1 && ReferenceEquals(DiscFiles(last)[0], tail), "Protected segments cannot be removed or moved out");
                    ExpectMessage(() => Call(ui, "AllocateDiscMenuItem_Click", null, EventArgs.Empty));
                    Assert(discs.Items.Count == 3 && ReferenceEquals(discs.Items[1], last), "Reallocation is blocked before modifying existing discs");
                }
                else Console.WriteLine("SKIP modal deletion, move and reallocation checks. Use --interactive on a Windows desktop.");
                Call(ui, "LstDiscsItemTriggerPar_Click", Tagged(DiscList(last)), EventArgs.Empty);
                Assert(Field<bool>(last, "IsGenPar"), "Protection preserves the disc's underlying PAR preference");

                if (interactive)
                {
                    Field<TextBox>(ui, "TxtVirtualDiskDataPath").Text = "never-mounted";
                    ExpectMessage(() => Call(ui, "ToggleVirtualDisk", DiscList(last)));
                    Assert(Field<object>(ui, "_virtualDisk") == null && !Directory.Exists("never-mounted"), "Mounting only the protected disc stops before driver or directory creation");
                }
                CheckVirtualDisk(first, last);

                FileItem appended = new FileItem(WriteSource("appended.bin", 700));
                files.Items.Add(appended);
                Call(ui, "AppendFiles");
                object newLast = Call(ui, "GetProtectedLastDisc");
                Assert(discs.Items.Count == 4 && !ReferenceEquals(newLast, last), "Appending past capacity creates and protects the new last disc");
                Assert(DiscFiles(first).Count == 1 && Field<long>(last, "Size") == 1000 && Field<long>(newLast, "Size") == 300,
                    "Append fills the previous last disc without changing earlier discs");
                Assert(ReferenceEquals(DiscFiles(last)[0], tail) && tail.StartPos == 400 && tail.Size == 600 &&
                    tail.DestName == "movie.bin.Segment_2_of_2", "Append preserves the existing final segment");
                FileItem appendHead = (FileItem)DiscFiles(last)[1];
                FileItem appendTail = (FileItem)DiscFiles(newLast)[0];
                Assert(appendHead.StartPos == 0 && appendHead.Size == 400 && appendTail.StartPos == 400 && appendTail.Size == 300 &&
                    appendHead.FileId == appendTail.FileId, "New split segments preserve all appended bytes and share a file identity");
                if (interactive)
                {
                    ExpectMessage(() => Call(ui, "AppendFiles"));
                    Assert(discs.Items.Count == 4 && DiscFiles(last).Count == 2, "Appending again does not duplicate assigned sources");
                }

                CheckOutput(ui, first, last, newLast);
                Assert((bool)Call(ui, "SaveCurrentSettings", false), "UI settings save succeeds");
                Assert(Settings.LoadSettings("Settings.xml").SkipLastDisc, "UI persists the enabled option");
                Settings restored = Settings.LoadSettings("Settings.xml");
                skip.Checked = false;
                Call(ui, "ApplySettingsToControls", restored);
                Assert(skip.Checked && Call(ui, "GetProtectedLastDisc") != null, "Applying a saved configuration restores protection");
                Assert(skip.Text == "不操作最后一张光盘" && skip.Right < Field<Button>(ui, "BtnRedoSettings").Left,
                    "New checkbox has the requested label and fits beside existing controls");
                skip.Checked = false;
                Assert(Call(ui, "GetProtectedLastDisc") == null, "Disabling the option restores normal behavior");
                object removable = discs.Items.Cast<object>().Last(disc => Field<bool>(disc, "IsAvailable"));
                Call(ui, "LstDiscsItem_Click", Tagged(DiscList(removable)), EventArgs.Empty);
                Assert(!discs.Items.Contains(removable), "Last disc can be deleted after protection is disabled");
            }
            using (MainUI initial = new MainUI())
            {
                Field<ListBox>(initial, "LstDiscs").Items.Clear();
                Field<ListBox>(initial, "LstFiles").Items.Clear();
                Field<CheckBox>(initial, "CBoxSkipLastDisc").Checked = true;
                Field<ListBox>(initial, "LstFiles").Items.Add(new FileItem(WriteSource("initial.bin", 10)));
                Call(initial, "AllocateDiscMenuItem_Click", null, EventArgs.Empty);
                Assert(Field<ListBox>(initial, "LstDiscs").Items.Count == 1, "Protection permits initial allocation when no discs exist");
                object originalLast = Call(initial, "GetProtectedLastDisc");
                Field<ListBox>(initial, "LstFiles").Items.Add(new FileItem(WriteSource("small-append.bin", 20)));
                Call(initial, "AppendFiles");
                Assert(Field<ListBox>(initial, "LstDiscs").Items.Count == 1 && ReferenceEquals(originalLast, Call(initial, "GetProtectedLastDisc")) &&
                    Field<long>(originalLast, "Size") == 30, "Append within available space retains the same protected last disc");
            }
            Console.WriteLine("Passed " + passed + " checks. Artifacts in " + Environment.CurrentDirectory);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
        finally { Environment.CurrentDirectory = previousDirectory; }
    }

    private static void CheckSettings()
    {
        File.WriteAllText("Settings.xml", "<Settings />");
        Assert(!Settings.LoadSettings("Settings.xml").SkipLastDisc, "Existing configurations default to protection disabled");
        Settings settings = new Settings();
        SettingsSnapshot before = settings.CreateSnapshot();
        settings.SkipLastDisc = true;
        SettingsSnapshot after = settings.CreateSnapshot();
        Assert(!before.ContentEquals(after) && after.ToSettings().SkipLastDisc && after.CreateSnapshot().SkipLastDisc,
            "Snapshots compare and restore the new option");
        settings.AddConfigHistory(before);
        settings.ConfigRedoHistory.Add(new SettingsHistoryEntry { Snapshot = after });
        Assert(settings.SaveSettings("roundtrip.xml"), "Settings serialize successfully");
        Settings loaded = Settings.LoadSettings("roundtrip.xml");
        Assert(loaded.SkipLastDisc && !loaded.ConfigHistory[0].Snapshot.SkipLastDisc && loaded.ConfigRedoHistory[0].Snapshot.SkipLastDisc,
            "XML retains protection and undo/redo history");
        new Settings().SaveSettings("Settings.xml");
    }

    private static void CheckVirtualDisk(object first, object last)
    {
        string data = Path.GetFullPath("vfs-data");
        string persisted = Path.Combine(data, "Test_Disc_2", "existing.par2");
        Directory.CreateDirectory(Path.GetDirectoryName(persisted));
        File.WriteAllText(persisted, "keep");
        Type vfsType = typeof(MainUI).Assembly.GetType("DiscHelper.VirtualDiskFileSystem", true);
        object vfs = Activator.CreateInstance(vfsType, new[] { DiscList(first, last), data, last });
        Assert(Call(vfs, "Find", "\\Test_Disc_1\\movie.bin.Segment_1_of_2") != null &&
            Call(vfs, "Find", "\\Test_Disc_2") == null, "Virtual disk excludes protected source mappings and persisted PAR files");
        Assert(File.Exists(persisted), "Virtual disk exclusion preserves files in the data directory");
        object normal = Activator.CreateInstance(vfsType, new object[] { DiscList(first, last), data, null });
        Assert(Call(normal, "Find", "\\Test_Disc_2\\movie.bin.Segment_2_of_2") != null,
            "Virtual disk includes the last disc when protection is disabled");
    }

    private static void CheckOutput(MainUI ui, object first, object previousLast, object newLast)
    {
        Settings settings = Field<Settings>(ui, "AllSettings");
        settings.ParExePath = Assembly.GetExecutingAssembly().Location;
        Field<CheckBox>(ui, "CBoxGenPar").Checked = true;
        Field<TextBox>(ui, "TxtParArgument").Text = "";
        Field<TextBox>(ui, "TxtOutputPath").Text = "output";
        ui.CreateControl();
        Field<RichTextBox>(ui, "TxtCMDOutput").CreateControl();
        BackgroundWorker worker = Field<BackgroundWorker>(ui, "DiscWorker");
        Exception error = null;
        worker.RunWorkerCompleted += (sender, args) => error = args.Error;
        Call(ui, "OutputFileDoWork", DiscList(first, previousLast, newLast));
        Assert(!Field<CheckBox>(ui, "CBoxSkipLastDisc").Enabled, "Protection option is fixed during background output");
        Stopwatch watch = Stopwatch.StartNew();
        while (worker.IsBusy && watch.ElapsedMilliseconds < 15000)
        {
            Application.DoEvents();
            Thread.Sleep(10);
        }
        Application.DoEvents();
        if (error != null) throw new Exception("Output worker failed", error);
        Assert(!worker.IsBusy, "Output worker completes");
        string newName = Field<string>(newLast, "Name");
        Assert(File.Exists(Path.Combine("output", "Test_Disc_1", "Test_Disc_1.par2")) &&
            File.Exists(Path.Combine("output", "Test_Disc_2", "Test_Disc_2.par2")) &&
            !Directory.GetFiles(Path.Combine("output", newName), "*.par2").Any(),
            "PAR generation includes previous discs and skips the global last disc");
        string protectedFile = Path.Combine("output", newName, ((FileItem)DiscFiles(newLast)[0]).DestName);
        FileItem protectedSegment = (FileItem)DiscFiles(newLast)[0];
        Assert(File.Exists(protectedFile) && File.ReadAllBytes(protectedFile).SequenceEqual(
            File.ReadAllBytes(protectedSegment.Name).Skip((int)protectedSegment.StartPos).Take((int)protectedSegment.Size)),
            "Regular file output preserves every byte of the protected segment");
        Field<TextBox>(ui, "TxtOutputPath").Text = "selected-output";
        Call(ui, "OutputFileDoWork", DiscList(first));
        watch.Restart();
        while (worker.IsBusy && watch.ElapsedMilliseconds < 15000) { Application.DoEvents(); Thread.Sleep(10); }
        Application.DoEvents();
        Assert(!worker.IsBusy && File.Exists(Path.Combine("selected-output", "Test_Disc_1", "Test_Disc_1.par2")),
            "Output selection does not redefine which disc is last");
    }

    private static object NewDisc(string name, params FileItem[] files)
    {
        object disc = Activator.CreateInstance(DiscType, new object[] { name, 1000L });
        foreach (FileItem file in files) Call(disc, "AddFileItem", file);
        return disc;
    }
    private static FileItem Segment(string source, string name, long start, long size, int id)
    {
        return new FileItem { Name = source, DestName = name, StartPos = start, Size = size, FileId = id };
    }
    private static string WriteSource(string name, int length)
    {
        File.WriteAllBytes(name, Enumerable.Range(0, length).Select(i => (byte)(i % 251)).ToArray());
        return Path.GetFullPath(name);
    }
    private static IList DiscList(params object[] discs)
    {
        IList list = (IList)Activator.CreateInstance(typeof(System.Collections.Generic.List<>).MakeGenericType(DiscType));
        foreach (object disc in discs) list.Add(disc);
        return list;
    }
    private static IList DiscFiles(object disc) { return Field<IList>(disc, "FileItems"); }
    private static ToolStripMenuItem Tagged(object tag) { return new ToolStripMenuItem { Tag = tag }; }
    private static T Field<T>(object target, string name) { return (T)target.GetType().GetField(name, Members).GetValue(target); }
    private static void Set(object target, string name, object value) { target.GetType().GetField(name, Members).SetValue(target, value); }
    private static object Call(object target, string method, params object[] arguments)
    {
        return target.GetType().GetMethod(method, Members).Invoke(target, arguments);
    }
    private static void ExpectMessage(Action action)
    {
        int closed = 0;
        IntPtr hook = IntPtr.Zero;
        WindowHook callback = (code, window, data) =>
        {
            if (code == 5)
            {
                closed++;
                PostMessage(window, 0x0111, new IntPtr(1), IntPtr.Zero);
            }
            return CallNextHookEx(hook, code, window, data);
        };
        using (ManualResetEvent completed = new ManualResetEvent(false))
        {
            Thread watchdog = new Thread(() =>
            {
                if (!completed.WaitOne(5000))
                {
                    Console.Error.WriteLine("A modal check requires an interactive Windows desktop.");
                    Environment.Exit(2);
                }
            }) { IsBackground = true };
            watchdog.Start();
            hook = SetWindowsHookEx(5, callback, IntPtr.Zero, GetCurrentThreadId());
            try { action(); }
            finally
            {
                UnhookWindowsHookEx(hook);
                completed.Set();
                watchdog.Join();
                GC.KeepAlive(callback);
            }
            Assert(closed > 0, "Protected operation displays its explanation");
        }
    }
    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        passed++;
        Console.WriteLine("PASS " + message);
    }
}
