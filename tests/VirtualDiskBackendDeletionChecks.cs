// Run from a Visual Studio Developer PowerShell after building DiscHelper in Debug.
// csc /nologo /out:DiscHelper\bin\Debug\VirtualDiskBackendDeletionChecks.exe /r:DiscHelper\bin\Debug\DiscHelper.exe /r:DiscHelper\bin\Debug\winfsp-msil.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll tests\VirtualDiskBackendDeletionChecks.cs
// .\DiscHelper\bin\Debug\VirtualDiskBackendDeletionChecks.exe --mounted
// Omit --mounted to run callback checks without mounting a WinFsp drive.
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;
using DiscHelper;
using Fsp;
using FileInfo = Fsp.Interop.FileInfo;

internal static class VirtualDiskBackendDeletionChecks
{
    private static readonly Type VfsType = typeof(MainUI).Assembly.GetType("DiscHelper.VirtualDiskFileSystem", true);
    private static readonly Type DiscType = typeof(MainUI).Assembly.GetType("DiscHelper.DiscItem", true);
    private static int passed;

    [STAThread]
    private static int Main(string[] args)
    {
        string previousDirectory = Environment.CurrentDirectory;
        string scratch = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(typeof(MainUI).Assembly.Location),
            "..", "..", "obj", "backend-deletion-checks-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(scratch);
        Environment.CurrentDirectory = scratch;
        try
        {
            CheckLookupAndCreate();
            CheckDirectoryEnumeration();
            CheckRenameAndDelete();
            CheckMappedDirectories();
            if (args.Contains("--mounted")) CheckMountedListOutput();
            Console.WriteLine("Passed " + passed + " checks. Artifacts in " + scratch);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
        finally { Environment.CurrentDirectory = previousDirectory; }
    }

    private static void CheckLookupAndCreate()
    {
        string data = Path.GetFullPath("lookup");
        Directory.CreateDirectory(data);
        string list = Path.Combine(data, "Disc_1.txt");
        string second = Path.Combine(data, "Disc_2.txt");
        File.WriteAllText(list, "old list");
        File.WriteAllText(second, "second list");
        FileSystemBase vfs = NewVfs(data);
        uint attributes;
        byte[] security = null;
        Assert(vfs.GetSecurityByName("\\Disc_1.txt", out attributes, ref security) == 0, "Loaded list is visible");
        File.Delete(list);
        Assert(vfs.GetSecurityByName("\\Disc_1.txt", out attributes, ref security) == unchecked((int)0xC0000034),
            "Lookup removes a list deleted from the real disk");
        CreateFile(vfs, "\\Disc_1.txt");
        Assert(File.Exists(list), "Deleted list can be created again without remounting");
        File.Delete(second);
        CreateFile(vfs, "\\Disc_2.txt");
        Assert(File.Exists(second), "Create also discards a deleted entry without an earlier lookup");
        File.WriteAllText(list, "keep existing");
        object node, handle;
        FileInfo info;
        string normalized;
        int status = vfs.Create("\\Disc_1.txt", 0, 0, 0x20, null, 0, out node, out handle, out info, out normalized);
        Assert(status == unchecked((int)0xC0000035) && File.ReadAllText(list) == "keep existing",
            "A file still present on the real disk retains collision protection");
    }

    private static void CheckDirectoryEnumeration()
    {
        string data = Path.GetFullPath("enumeration");
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data, "a.txt"), "a");
        File.WriteAllText(Path.Combine(data, "b.txt"), "b");
        FileSystemBase vfs = NewVfs(data);
        object root, handle;
        Open(vfs, "\\", out root, out handle);
        try
        {
            object context = null;
            FileInfo info;
            string name;
            Assert(vfs.ReadDirectoryEntry(root, handle, null, null, ref context, out name, out info) && name == "a.txt",
                "Directory enumeration starts with the expected entry");
            File.Delete(Path.Combine(data, "b.txt"));
            Assert(!vfs.ReadDirectoryEntry(root, handle, null, null, ref context, out name, out info),
                "An entry deleted during enumeration is skipped");
            File.Delete(Path.Combine(data, "a.txt"));
            context = null;
            Assert(!vfs.ReadDirectoryEntry(root, handle, null, null, ref context, out name, out info),
                "A fresh directory enumeration excludes externally deleted entries");
        }
        finally { vfs.Close(root, handle); }
    }

    private static void CheckRenameAndDelete()
    {
        string data = Path.GetFullPath("rename");
        Directory.CreateDirectory(Path.Combine(data, "empty"));
        File.WriteAllText(Path.Combine(data, "old.txt"), "old");
        File.WriteAllText(Path.Combine(data, "target.txt"), "target");
        File.WriteAllText(Path.Combine(data, "empty", "deleted.txt"), "deleted");
        Directory.CreateDirectory(Path.Combine(data, "gone"));
        File.WriteAllText(Path.Combine(data, "gone", "deleted.txt"), "deleted");
        FileSystemBase vfs = NewVfs(data);
        object node, handle;
        Open(vfs, "\\old.txt", out node, out handle);
        try
        {
            File.Delete(Path.Combine(data, "target.txt"));
            Assert(vfs.Rename(node, handle, "\\old.txt", "\\target.txt", false) == 0,
                "Renaming to an externally deleted name succeeds");
        }
        finally { vfs.Close(node, handle); }
        Assert(File.ReadAllText(Path.Combine(data, "target.txt")) == "old", "Rename preserves file contents");
        Open(vfs, "\\empty", out node, out handle);
        try
        {
            File.Delete(Path.Combine(data, "empty", "deleted.txt"));
            Assert(vfs.CanDelete(node, handle, "\\empty") == 0,
                "Deleted cached children do not prevent removal of an empty directory");
        }
        finally { vfs.Close(node, handle); }
        File.Delete(Path.Combine(data, "gone", "deleted.txt"));
        Directory.Delete(Path.Combine(data, "gone"));
        uint attributes;
        byte[] security = null;
        Assert(vfs.GetSecurityByName("\\gone", out attributes, ref security) == unchecked((int)0xC0000034),
            "An externally deleted ordinary directory is removed from the namespace");
    }

    private static void CheckMappedDirectories()
    {
        string data = Path.GetFullPath("mapping");
        Directory.CreateDirectory(Path.Combine(data, "Disc_1"));
        string persisted = Path.Combine(data, "Disc_1", "list.txt");
        File.WriteAllText(persisted, "list");
        string source = Path.GetFullPath("source.bin");
        File.WriteAllText(source, "source bytes");
        IList discs = NewDiscs("Disc_1", new FileItem(source));
        FileSystemBase vfs = NewVfs(data, discs);
        File.Delete(persisted);
        Directory.Delete(Path.Combine(data, "Disc_1"));
        uint attributes;
        byte[] security = null;
        Assert(vfs.GetSecurityByName("\\Disc_1", out attributes, ref security) == 0,
            "A disc directory survives backend deletion while it contains source mappings");
        Assert(vfs.GetSecurityByName("\\Disc_1\\source.bin", out attributes, ref security) == 0,
            "Backend cleanup preserves mapped source files");
        Assert(vfs.GetSecurityByName("\\Disc_1\\list.txt", out attributes, ref security) == unchecked((int)0xC0000034),
            "Backend cleanup removes ordinary files within mapped directories");
        CreateFile(vfs, "\\Disc_1\\list.txt");
        Assert(File.Exists(persisted), "Writing into the retained disc directory recreates its backend directory");
        File.Delete(source);
        Assert(vfs.GetSecurityByName("\\Disc_1\\source.bin", out attributes, ref security) == 0,
            "Source mappings retain their existing behavior when a source is missing");
    }

    private static void CheckMountedListOutput()
    {
        string data = Path.GetFullPath("mounted-data");
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data, "Disc_1.txt"), "list from previous mount");
        FileSystemBase vfs = NewVfs(data);
        string mount = Enumerable.Range('D', 'Z' - 'D' + 1).Reverse().Select(letter => ((char)letter) + ":")
            .First(candidate => !Environment.GetLogicalDrives().Contains(candidate + "\\", StringComparer.OrdinalIgnoreCase));
        bool mounted = false;
        try
        {
            mounted = (bool)VfsType.GetMethod("Mount").Invoke(vfs, new object[] { mount });
            Assert(mounted, "WinFsp integration mount succeeds");
            new Settings().SaveSettings("Settings.xml");
            using (MainUI ui = new MainUI())
            {
                Field<TextBox>(ui, "TxtOutputPath").Text = mount + "\\";
                IList discs = NewDiscs("Disc_1");
                MethodInfo output = typeof(MainUI).GetMethod("OutputFileListTxt", BindingFlags.Instance | BindingFlags.NonPublic);
                // Exercise both a file loaded at mount and a file created during the same mount.
                for (int iteration = 0; iteration < 3; iteration++)
                {
                    Assert(File.Exists(mount + "\\Disc_1.txt"), "List is visible before external deletion " + iteration);
                    Directory.GetFiles(mount + "\\");
                    File.Delete(Path.Combine(data, "Disc_1.txt"));
                    output.Invoke(ui, new object[] { discs });
                    Assert(ReadBackendText(Path.Combine(data, "Disc_1.txt")).StartsWith("Disc_1"),
                        "Actual list output succeeds immediately after external deletion " + iteration);
                    Assert(Directory.GetFiles(mount + "\\", "Disc_1.txt").Length == 1,
                        "Mounted directory contains exactly one regenerated list " + iteration);
                }
                output.Invoke(ui, new object[] { discs });
                Assert(ReadBackendText(Path.Combine(data, "Disc_1.txt")).StartsWith("Disc_1"),
                    "Actual list output still overwrites a list that exists");
            }
        }
        finally
        {
            if (mounted) VfsType.GetMethod("Unmount").Invoke(vfs, null);
        }
    }

    private static string ReadBackendText(string path)
    {
        // WinFsp may finish closing its backend handle after the caller has returned.
        using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete))
        using (StreamReader reader = new StreamReader(stream)) return reader.ReadToEnd();
    }

    private static FileSystemBase NewVfs(string data, IList discs = null)
    {
        return (FileSystemBase)Activator.CreateInstance(VfsType, new object[] { discs, data, null });
    }

    private static IList NewDiscs(string name, FileItem file = null)
    {
        object disc = Activator.CreateInstance(DiscType, new object[] { name, 1000L });
        if (file != null) DiscType.GetMethod("AddFileItem").Invoke(disc, new object[] { file });
        IList list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(DiscType));
        list.Add(disc);
        return list;
    }

    private static T Field<T>(object target, string name)
    {
        return (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(target);
    }

    private static void CreateFile(FileSystemBase vfs, string path)
    {
        object node, handle;
        FileInfo info;
        string normalized;
        int status = vfs.Create(path, 0, 0, 0x20, null, 0, out node, out handle, out info, out normalized);
        Assert(status == 0, "Create succeeds for " + path + " (status " + status + ")");
        vfs.Close(node, handle);
    }

    private static void Open(FileSystemBase vfs, string path, out object node, out object handle)
    {
        FileInfo info;
        string normalized;
        int status = vfs.Open(path, 0, 0, out node, out handle, out info, out normalized);
        if (status != 0) throw new Exception("Open failed for " + path + " with " + status);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception("FAIL " + message);
        passed++;
        Console.WriteLine("PASS " + message);
    }
}
