using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace DiscHelper
{
    internal enum ImgBurnJobState { Pending, Burning, Completed, Failed }

    internal sealed class ImgBurnJob
    {
        private readonly DateTime _nameTimestamp;
        public string Name { get; private set; }
        public string SourceFolder { get; set; }
        public ImgBurnJobState State { get; internal set; }
        public string LogPath { get; internal set; }
        public string ExecutedCommand { get; internal set; }

        public ImgBurnJob(string name, string sourceFolder, DateTime? nameTimestamp = null)
        {
            _nameTimestamp = nameTimestamp ?? DateTime.Now;
            Name = name;
            SourceFolder = sourceFolder;
        }

        public string GetDiscName(bool appendTimestamp)
        {
            return appendTimestamp ? Name + "_" + _nameTimestamp.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) : Name;
        }
    }

    internal sealed class ImgBurnOptions
    {
        public string ExecutablePath;
        public string Drive;
        public bool Eject;
        public bool Verify;
        public bool AppendTimestamp;
        public string ArgumentTemplate;
        public ImgBurnCommand PreparedCommand;
    }

    internal sealed class ImgBurnCommand
    {
        public string ExecutablePath { get; private set; }
        public string Arguments { get; private set; }
        public string WorkingDirectory { get; private set; }
        public string LogPath { get; private set; }
        public bool Verify { get; private set; }
        public string CommandLine
        {
            get
            {
                var command = new StringBuilder();
                PasteArguments.AppendArgument(command, ExecutablePath);
                return command.ToString() + " " + Arguments;
            }
        }

        public ImgBurnCommand(string executablePath, string arguments, string workingDirectory, string logPath, bool verify)
        {
            ExecutablePath = executablePath;
            Arguments = arguments;
            WorkingDirectory = workingDirectory;
            LogPath = logPath;
            Verify = verify;
        }
    }

    internal sealed class ImgBurnResult
    {
        public bool Succeeded { get; private set; }
        public string Message { get; private set; }
        public string LogPath { get; private set; }

        public ImgBurnResult(bool succeeded, string message, string logPath = null)
        {
            Succeeded = succeeded;
            Message = message;
            LogPath = logPath;
        }
    }

    internal interface IImgBurnRunner
    {
        Task<ImgBurnResult> RunAsync(ImgBurnJob job, ImgBurnOptions options);
    }

    internal sealed class ImgBurnQueue
    {
        private readonly List<ImgBurnJob> _jobs;
        private readonly IImgBurnRunner _runner;
        private int _index;
        public IReadOnlyList<ImgBurnJob> Jobs { get { return _jobs.AsReadOnly(); } }
        public ImgBurnJob Current { get { return _index < _jobs.Count ? _jobs[_index] : null; } }
        public bool IsBurning { get; private set; }
        public int CompletedCount { get { return _index; } }

        public ImgBurnQueue(IEnumerable<ImgBurnJob> jobs, IImgBurnRunner runner)
        {
            _jobs = jobs.ToList();
            _runner = runner;
        }

        public async Task<ImgBurnResult> BurnCurrentAsync(ImgBurnOptions options)
        {
            if (IsBurning) throw new InvalidOperationException("当前光盘尚未结束刻录。");
            ImgBurnJob job = Current;
            if (job == null) throw new InvalidOperationException("刻录队列已经完成。");
            IsBurning = true;
            job.State = ImgBurnJobState.Burning;
            try
            {
                ImgBurnResult result = await _runner.RunAsync(job, options);
                job.LogPath = result.LogPath;
                job.State = result.Succeeded ? ImgBurnJobState.Completed : ImgBurnJobState.Failed;
                if (result.Succeeded) _index++;
                return result;
            }
            catch (Exception ex)
            {
                job.State = ImgBurnJobState.Failed;
                return new ImgBurnResult(false, ex.Message, job.LogPath);
            }
            finally { IsBurning = false; }
        }
    }

    internal sealed class ImgBurnProcessRunner : IImgBurnRunner
    {
        internal const string DefaultArgumentTemplate =
            "/MODE BUILD /BUILDINPUTMODE STANDARD /BUILDOUTPUTMODE DEVICE " +
            "/SRC {SourceFolder} /DEST {Drive} /FILESYSTEM UDF /UDFREVISION 2.50 /VOLUMELABEL {DiscName} " +
            "/ROOTFOLDER YES /PRESERVEFULLPATHNAMES NO /RECURSESUBDIRECTORIES YES " +
            "/INCLUDEHIDDENFILES YES /INCLUDESYSTEMFILES YES /INCLUDEARCHIVEFILESONLY NO /CLEARARCHIVEATTRIBUTE NO " +
            "/BDMVFOLDERS NO /CERTIFICATEFOLDER NO /DELETESOURCE NO /DELETEIMAGE NO /TESTMODE NO " +
            "/VERIFY {Verify} /EJECT {Eject} /START /WAITFORMEDIA /CLOSE /NOIMAGEDETAILS /LANGID 2057 " +
            "/LOG {LogPath} /SETTINGS {SettingsPath} /NOSAVESETTINGS /PORTABLE";

        private static readonly Regex TemplateToken = new Regex(
            "\\{(?<name>SourceFolder|Drive|DiscName|Verify|Eject|LogPath|SettingsPath)\\}",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CommandLineToArgvW(string commandLine, out int count);
        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);

        private readonly string _logRoot;

        public ImgBurnProcessRunner(string logRoot)
        {
            _logRoot = Path.GetFullPath(logRoot);
        }

        public static string FindExecutable(string configuredPath)
        {
            if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath))
                return Path.GetFullPath(configuredPath);
            foreach (string root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) })
            {
                if (string.IsNullOrEmpty(root)) continue;
                string path = Path.Combine(root, "ImgBurn", "ImgBurn.exe");
                if (File.Exists(path)) return path;
            }
            return configuredPath ?? string.Empty;
        }

        public static string BuildArguments(ImgBurnJob job, ImgBurnOptions options, string logPath, string settingsPath, bool allowMissingDrive = false)
        {
            string discName = job.GetDiscName(options.AppendTimestamp);
            if (string.IsNullOrWhiteSpace(job.Name) || discName.Length > 126)
                throw new InvalidOperationException("光盘名称不能为空，且不能超过 UDF 卷标的 126 字符上限。");
            string drive = ResolveDrive(options.Drive, allowMissingDrive);
            string source = Path.GetFullPath(job.SourceFolder);
            if (!source.EndsWith(Path.DirectorySeparatorChar.ToString())) source += Path.DirectorySeparatorChar;
            string template = options.ArgumentTemplate ?? DefaultArgumentTemplate;
            if (string.IsNullOrWhiteSpace(template)) throw new InvalidOperationException("请输入命令参数模板。");
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "SourceFolder", source }, { "Drive", drive }, { "DiscName", discName },
                { "Verify", options.Verify ? "YES" : "NO" }, { "Eject", options.Eject ? "YES" : "NO" },
                { "LogPath", Path.GetFullPath(logPath) }, { "SettingsPath", Path.GetFullPath(settingsPath) }
            };
            string[] templateArguments = ParseArguments(template.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' '));
            var arguments = new StringBuilder();
            foreach (string templateArgument in templateArguments)
            {
                // Expand each argument once so braces in replacement values remain literal.
                string expanded = TemplateToken.Replace(templateArgument, match => values[match.Groups["name"].Value]);
                // Quote the complete argument after combining variables with literal text.
                PasteArguments.AppendArgument(arguments, expanded);
            }
            return arguments.ToString();
        }

        private static string ResolveDrive(string selectedDrive, bool allowMissingDrive)
        {
            string drive = (selectedDrive ?? string.Empty).Trim().TrimEnd('\\');
            if (allowMissingDrive && drive.Length == 0) return "{Drive}";
            if (drive.Length != 2 || !char.IsLetter(drive[0]) || drive[1] != ':')
                throw new InvalidOperationException("请选择刻录机盘符。");
            return drive.ToUpperInvariant();
        }

        public string CreateSessionDirectory()
        {
            return Path.Combine(_logRoot, DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N"));
        }

        public ImgBurnCommand PrepareCommand(ImgBurnJob job, ImgBurnOptions options, string sessionDirectory = null, bool allowMissingDrive = false)
        {
            string session = sessionDirectory ?? CreateSessionDirectory();
            string arguments = BuildArguments(job, options, Path.Combine(session, "ImgBurn.log"), Path.Combine(session, "ImgBurn.ini"), allowMissingDrive);
            string[] parsed = ParseArguments(arguments);
            string log = GetSwitchValue(parsed, "/LOG");
            string verify = GetSwitchValue(parsed, "/VERIFY");
            return new ImgBurnCommand(Path.GetFullPath(options.ExecutablePath), arguments, session,
                string.IsNullOrWhiteSpace(log) ? null : Path.GetFullPath(Path.Combine(session, log)),
                verify == null ? options.Verify : string.Equals(verify, "YES", StringComparison.OrdinalIgnoreCase));
        }

        internal static string[] ParseArguments(string arguments)
        {
            int count;
            IntPtr memory = CommandLineToArgvW("ImgBurn.exe " + arguments, out count);
            if (memory == IntPtr.Zero) throw new InvalidOperationException("无法解析命令参数。");
            try
            {
                var result = new string[Math.Max(0, count - 1)];
                for (int i = 1; i < count; i++) result[i - 1] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(memory, i * IntPtr.Size));
                return result;
            }
            finally { LocalFree(memory); }
        }

        private static string GetSwitchValue(string[] arguments, string name)
        {
            for (int i = 0; i + 1 < arguments.Length; i++)
                if (string.Equals(arguments[i], name, StringComparison.OrdinalIgnoreCase)) return arguments[i + 1];
            return null;
        }

        public Task<ImgBurnResult> RunAsync(ImgBurnJob job, ImgBurnOptions options)
        {
            return Task.Run(() =>
            {
                ResolveDrive(options.Drive, false);
                if (!File.Exists(options.ExecutablePath))
                    throw new FileNotFoundException("找不到 ImgBurn.exe，请重新选择程序。", options.ExecutablePath);
                if (!Directory.Exists(job.SourceFolder))
                    throw new DirectoryNotFoundException("光盘来源文件夹不存在，请检查输出位置或虚拟磁盘挂载状态。" + Environment.NewLine + job.SourceFolder);
                if (!Directory.EnumerateFileSystemEntries(job.SourceFolder).Any())
                    throw new InvalidOperationException("光盘来源文件夹为空，未启动刻录。" + Environment.NewLine + job.SourceFolder);
                ImgBurnCommand command = options.PreparedCommand ?? PrepareCommand(job, options);
                Directory.CreateDirectory(command.WorkingDirectory);
                job.LogPath = command.LogPath;
                job.ExecutedCommand = command.CommandLine;
                File.WriteAllText(Path.Combine(command.WorkingDirectory, "Command.txt"), command.CommandLine, Encoding.UTF8);
                string previousLog = command.LogPath != null && File.Exists(command.LogPath) ? File.ReadAllText(command.LogPath) : string.Empty;
                var startInfo = new ProcessStartInfo(command.ExecutablePath, command.Arguments)
                {
                    UseShellExecute = true,
                    WorkingDirectory = command.WorkingDirectory
                };
                using (Process process = Process.Start(startInfo))
                {
                    if (process == null) throw new InvalidOperationException("ImgBurn 未返回可跟踪的进程，队列已暂停。");
                    process.WaitForExit();
                    string log = command.LogPath != null && File.Exists(command.LogPath) ? File.ReadAllText(command.LogPath) : string.Empty;
                    if (previousLog.Length > 0 && log.StartsWith(previousLog, StringComparison.Ordinal)) log = log.Substring(previousLog.Length);
                    return InterpretResult(process.ExitCode, log, command.Verify, command.LogPath);
                }
            });
        }

        public static ImgBurnResult InterpretResult(int exitCode, string log, bool verify, string logPath)
        {
            string[] descriptions = { "", "刻录未能开始，请检查空白光盘和刻录机。", "刻录失败。", "刻录后校验失败。",
                "刻录已中止。", "校验已中止。" };
            if (exitCode != 0)
                return new ImgBurnResult(false, exitCode > 0 && exitCode < descriptions.Length
                    ? descriptions[exitCode] : "ImgBurn 异常退出，退出码 " + exitCode + "。", logPath);

            // Closing ImgBurn while it is waiting for media can also return zero.
            // Require the successful write (and optional verify) in this job's own English log.
            int write = new[] { "Writing LeadIn", "Writing Session", "Writing Track", "Writing Sectors" }
                .Select(marker => log.IndexOf(marker, StringComparison.OrdinalIgnoreCase)).Where(index => index >= 0).DefaultIfEmpty(-1).Min();
            int writeDone = FindCompletionInOperation(log, write);
            bool success = write >= 0 && writeDone > write;
            if (success && verify)
            {
                int verifying = log.IndexOf("Verifying Sectors", writeDone, StringComparison.OrdinalIgnoreCase);
                int verified = FindCompletionInOperation(log, verifying);
                success = verifying >= 0 && verified > verifying;
            }
            if (!success)
                return new ImgBurnResult(false, "未确认本张光盘刻录" + (verify ? "和校验" : "") + "成功，队列已暂停。请检查 ImgBurn 日志后重试。", logPath);
            return new ImgBurnResult(true, "刻录" + (verify ? "和校验" : "") + "已完成。", logPath);
        }

        private static int FindCompletionInOperation(string log, int start)
        {
            if (start < 0) return -1;
            int completed = log.IndexOf("Operation Successfully Completed!", start, StringComparison.OrdinalIgnoreCase);
            int nextOperation = log.IndexOf("Operation Started!", start, StringComparison.OrdinalIgnoreCase);
            return completed >= 0 && (nextOperation < 0 || completed < nextOperation) ? completed : -1;
        }
    }
}
