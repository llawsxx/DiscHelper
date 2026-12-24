using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace DiscHelper
{
    internal sealed class ImgBurnDialog : Form
    {
        private readonly Settings _settings;
        private readonly string _mountedRoot;
        private readonly string _outputRoot;
        private readonly TextBox _executable = new TextBox();
        private readonly ComboBox _drive = new ComboBox();
        private readonly TextBox _sourceRoot = new TextBox();
        private readonly CheckBox _useVirtualDisk = new CheckBox();
        private readonly CheckBox _autoStart = new CheckBox();
        private readonly CheckBox _eject = new CheckBox();
        private readonly CheckBox _verify = new CheckBox();
        private readonly CheckBox _appendTimestamp = new CheckBox();
        private readonly ListView _jobs = new ListView();
        private readonly Label _nextDisc = new Label();
        private readonly TextBox _status = new TextBox();
        private readonly TextBox _argumentTemplate = new TextBox();
        private readonly TextBox _finalCommand = new TextBox();
        private readonly Button _resetCommand = new Button();
        private readonly Button _copyCommand = new Button();
        private readonly ImgBurnProcessRunner _processRunner;
        private ImgBurnCommand _preparedCommand;
        private ImgBurnJob _previewJob;
        private string _previewSession;
        private readonly Button _startQueue = new Button();
        private readonly Button _startDisc = new Button();
        private readonly Button _pause = new Button();
        private readonly Button _browseSource = new Button();
        private readonly Button _browseExecutable = new Button();
        private readonly Button _refreshDrive = new Button();
        private readonly Button _openLog = new Button();
        private readonly Button _close = new Button();
        private ImgBurnQueue _queue;
        private bool _armed;
        private bool _loopRunning;
        private string _lastLog;

        public ImgBurnDialog(IEnumerable<string> discNames, Settings settings, string mountedRoot, string outputRoot)
        {
            _settings = settings;
            _processRunner = new ImgBurnProcessRunner(Path.Combine(Path.GetDirectoryName(Path.GetFullPath("Settings.xml")), "ImgBurnLogs"));
            _mountedRoot = mountedRoot;
            _outputRoot = outputRoot;
            Text = "ImgBurn 批量刻录辅助";
            ShowIcon = false;
            StartPosition = FormStartPosition.CenterParent;
            Font = new Font("微软雅黑", 9F);
            ClientSize = new Size(920, 820);
            MinimumSize = new Size(780, 720);
            MaximizeBox = true;

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 1, RowCount = 11 };
            foreach (int height in new[] { 35, 35, 35, 35, 35, 65 })
                layout.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 135));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 105));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 80));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
            Controls.Add(layout);

            _executable.Text = ImgBurnProcessRunner.FindExecutable(settings.ImgBurnExePath);
            _executable.Dock = DockStyle.Fill;
            _browseExecutable.Text = "选择程序...";
            _browseExecutable.Click += BrowseExecutable_Click;
            layout.Controls.Add(PathRow("ImgBurn", _executable, _browseExecutable), 0, 0);

            _drive.DropDownStyle = ComboBoxStyle.DropDownList;
            _drive.Dock = DockStyle.Fill;
            _refreshDrive.Text = "刷新刻录机";
            _refreshDrive.Click += (sender, args) => RefreshDrives();
            layout.Controls.Add(PathRow("刻录机盘符", _drive, _refreshDrive), 0, 1);

            _useVirtualDisk.Text = "使用已挂载的虚拟磁盘";
            _useVirtualDisk.AutoSize = true;
            _useVirtualDisk.Enabled = !string.IsNullOrWhiteSpace(_mountedRoot);
            _useVirtualDisk.Checked = _useVirtualDisk.Enabled;
            _useVirtualDisk.CheckedChanged += (sender, args) => UpdateSourceRoot();
            var sourceChoice = new FlowLayoutPanel { Dock = DockStyle.Fill };
            sourceChoice.Controls.Add(_useVirtualDisk);
            sourceChoice.Controls.Add(new Label { Text = "未选中时使用输出文件夹", AutoSize = true, Padding = new Padding(12, 4, 0, 0) });
            layout.Controls.Add(sourceChoice, 0, 2);

            _sourceRoot.Dock = DockStyle.Fill;
            _sourceRoot.TextChanged += (sender, args) => UpdateSourceFolders();
            _browseSource.Text = "选择文件夹...";
            _browseSource.Click += BrowseSource_Click;
            layout.Controls.Add(PathRow("文件夹根目录", _sourceRoot, _browseSource), 0, 3);

            _autoStart.Text = "放入光盘后立即刻录";
            _autoStart.AutoSize = true;
            _autoStart.Checked = settings.ImgBurnAutoStart;
            _eject.Text = "刻录完成后自动弹出";
            _eject.AutoSize = true;
            _eject.Checked = settings.ImgBurnEject;
            _verify.Text = "刻录后校验";
            _verify.AutoSize = true;
            _verify.Checked = settings.ImgBurnVerify;
            _appendTimestamp.Text = "光盘名称添加日期时间后缀";
            _appendTimestamp.AutoSize = true;
            _appendTimestamp.Checked = settings.ImgBurnAppendTimestamp;
            var options = new FlowLayoutPanel { Dock = DockStyle.Fill };
            options.Controls.AddRange(new Control[] { _autoStart, _eject, _verify, _appendTimestamp });
            layout.Controls.Add(options, 0, 4);

            _nextDisc.Dock = DockStyle.Fill;
            _nextDisc.Font = new Font(Font.FontFamily, 15F, FontStyle.Bold);
            _nextDisc.TextAlign = ContentAlignment.MiddleLeft;
            _nextDisc.AutoEllipsis = true;
            layout.Controls.Add(_nextDisc, 0, 5);

            _jobs.Dock = DockStyle.Fill;
            _jobs.View = View.Details;
            _jobs.CheckBoxes = true;
            _jobs.FullRowSelect = true;
            _jobs.GridLines = true;
            _jobs.Columns.Add("光盘名称", 320);
            _jobs.Columns.Add("状态", 110);
            _jobs.Columns.Add("来源文件夹", 420);
            DateTime nameTimestamp = DateTime.Now;
            foreach (string name in discNames)
            {
                var job = new ImgBurnJob(name, string.Empty, nameTimestamp);
                var item = new ListViewItem(new[] { name, "待刻录", "" }) { Checked = true, Tag = job };
                _jobs.Items.Add(item);
            }
            _jobs.ItemCheck += (sender, args) =>
            {
                if (_queue != null) args.NewValue = args.CurrentValue;
                else if (IsHandleCreated) BeginInvoke(new Action(UpdateState));
            };
            layout.Controls.Add(_jobs, 0, 6);

            _argumentTemplate.Dock = DockStyle.Fill;
            _argumentTemplate.Multiline = true;
            _argumentTemplate.ScrollBars = ScrollBars.Vertical;
            _argumentTemplate.Font = new Font("Consolas", 9F);
            _argumentTemplate.Text = settings.ImgBurnArgumentTemplate ?? ImgBurnProcessRunner.DefaultArgumentTemplate;
            _resetCommand.Text = "恢复默认命令";
            _resetCommand.Dock = DockStyle.Fill;
            _resetCommand.Click += (sender, args) => _argumentTemplate.Text = ImgBurnProcessRunner.DefaultArgumentTemplate;
            var editor = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2 };
            editor.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            editor.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 115));
            editor.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            editor.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
            editor.Controls.Add(_argumentTemplate, 0, 0);
            editor.SetColumnSpan(_argumentTemplate, 2);
            editor.Controls.Add(new Label { Dock = DockStyle.Fill, Text = "可用变量 {SourceFolder} {DiscName} {Drive} {Eject} {Verify} {LogPath} {SettingsPath}\r\n变量会自动处理路径引号。修改参数后以下方最终命令为准。" }, 0, 1);
            editor.Controls.Add(_resetCommand, 1, 1);
            var editorGroup = new GroupBox { Dock = DockStyle.Fill, Text = "命令参数模板（可编辑）", Padding = new Padding(6, 18, 6, 4) };
            editorGroup.Controls.Add(editor);
            layout.Controls.Add(editorGroup, 0, 7);

            _finalCommand.Dock = DockStyle.Fill;
            _finalCommand.Multiline = true;
            _finalCommand.ReadOnly = true;
            _finalCommand.ScrollBars = ScrollBars.Vertical;
            _finalCommand.Font = new Font("Consolas", 9F);
            var commandGroup = new GroupBox { Dock = DockStyle.Fill, Text = "当前光盘的最终命令", Padding = new Padding(6, 18, 6, 4) };
            commandGroup.Controls.Add(_finalCommand);
            layout.Controls.Add(commandGroup, 0, 8);

            _status.Dock = DockStyle.Fill;
            _status.Multiline = true;
            _status.ReadOnly = true;
            _status.ScrollBars = ScrollBars.Vertical;
            _status.Text = "勾选需要刻录的光盘，再启动队列。每个文件夹刻录为一张光盘，名称同时用作卷标。";
            layout.Controls.Add(_status, 0, 9);

            _startQueue.Text = "启动队列";
            _startQueue.Width = 100;
            _startQueue.Click += StartQueue_Click;
            _startDisc.Text = "开始当前光盘";
            _startDisc.Width = 115;
            _startDisc.Click += async (sender, args) => await BurnNextAsync();
            _pause.Text = "暂停队列";
            _pause.Width = 100;
            _pause.Click += (sender, args) =>
            {
                _armed = false;
                _status.Text = _queue != null && _queue.IsBurning
                    ? "当前任务结束后暂停队列。如需中止当前刻录，请在 ImgBurn 中操作。"
                    : "队列已暂停，继续后仍从当前光盘开始。";
                UpdateState();
            };
            _openLog.Text = "打开日志";
            _openLog.Width = 90;
            _openLog.Click += (sender, args) =>
            {
                try { Process.Start(new ProcessStartInfo(_lastLog) { UseShellExecute = true }); }
                catch (Exception ex) { _status.Text = "无法打开日志。" + ex.Message; }
            };
            _copyCommand.Text = "复制命令";
            _copyCommand.Width = 90;
            _copyCommand.Click += (sender, args) =>
            {
                try { if (_finalCommand.TextLength > 0) Clipboard.SetText(_finalCommand.Text); }
                catch (Exception ex) { _status.Text = "无法复制命令。" + ex.Message; }
            };
            _close.Text = "关闭";
            _close.Width = 80;
            _close.Click += (sender, args) => Close();
            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(0, 5, 0, 0) };
            actions.Controls.AddRange(new Control[] { _startQueue, _startDisc, _pause, _openLog, _copyCommand, _close });
            layout.Controls.Add(actions, 0, 10);

            FormClosing += Dialog_FormClosing;
            _argumentTemplate.TextChanged += (sender, args) => UpdateCommandPreview();
            _executable.TextChanged += (sender, args) => UpdateCommandPreview();
            _drive.SelectedIndexChanged += (sender, args) => UpdateCommandPreview();
            _eject.CheckedChanged += (sender, args) => UpdateCommandPreview();
            _verify.CheckedChanged += (sender, args) => UpdateCommandPreview();
            _appendTimestamp.CheckedChanged += (sender, args) => UpdateState();
            RefreshDrives();
            UpdateSourceRoot();
            UpdateState();
        }

        private static Control PathRow(string caption, Control input, Button browse)
        {
            var row = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, Margin = Padding.Empty };
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 100));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 110));
            row.Controls.Add(new Label { Text = caption, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 0, 0);
            row.Controls.Add(input, 1, 0);
            browse.Dock = DockStyle.Fill;
            row.Controls.Add(browse, 2, 0);
            return row;
        }

        private void BrowseExecutable_Click(object sender, EventArgs e)
        {
            using (var dialog = new OpenFileDialog { Title = "选择 ImgBurn.exe", Filter = "ImgBurn 程序|ImgBurn.exe|可执行程序|*.exe", CheckFileExists = true })
                if (dialog.ShowDialog(this) == DialogResult.OK) _executable.Text = dialog.FileName;
        }

        private void BrowseSource_Click(object sender, EventArgs e)
        {
            using (var dialog = new FolderBrowserDialog { Description = "选择包含各张光盘文件夹的根目录" })
            {
                if (Directory.Exists(_sourceRoot.Text)) dialog.SelectedPath = _sourceRoot.Text;
                if (dialog.ShowDialog(this) == DialogResult.OK) _sourceRoot.Text = dialog.SelectedPath;
            }
        }

        private void RefreshDrives()
        {
            string selected = _drive.SelectedItem as string ?? _settings.ImgBurnDrive;
            _drive.Items.Clear();
            try
            {
                foreach (DriveInfo drive in DriveInfo.GetDrives().Where(item => item.DriveType == DriveType.CDRom))
                    _drive.Items.Add(drive.Name.TrimEnd('\\'));
                if (_drive.Items.Contains(selected)) _drive.SelectedItem = selected;
                else if (_drive.Items.Count > 0) _drive.SelectedIndex = 0;
                if (_drive.Items.Count == 0) _status.Text = "未检测到光驱，仍可生成和复制命令，盘符保留 {Drive}。刻录前请连接刻录机并点击“刷新刻录机”。";
            }
            catch (Exception ex) { _status.Text = "无法枚举刻录机。" + ex.Message; }
            UpdateCommandPreview();
        }

        private void UpdateSourceRoot()
        {
            _sourceRoot.Text = _useVirtualDisk.Checked ? _mountedRoot : _outputRoot;
            UpdateState();
        }

        private void UpdateSourceFolders()
        {
            foreach (ListViewItem item in _jobs.Items)
            {
                var job = (ImgBurnJob)item.Tag;
                try { job.SourceFolder = ResolveSourceFolder(_sourceRoot.Text, job.Name); }
                catch { job.SourceFolder = string.Empty; }
                item.SubItems[2].Text = job.SourceFolder;
            }
            UpdateCommandPreview();
        }

        private ImgBurnOptions ReadOptions()
        {
            return new ImgBurnOptions { ExecutablePath = _executable.Text.Trim(), Drive = _drive.SelectedItem as string,
                Eject = _eject.Checked, Verify = _verify.Checked, AppendTimestamp = _appendTimestamp.Checked, ArgumentTemplate = _argumentTemplate.Text };
        }

        private void UpdateCommandPreview()
        {
            if (_queue != null && _queue.IsBurning) return;
            ImgBurnJob current = _queue == null ? _jobs.CheckedItems.Cast<ListViewItem>().Select(item => (ImgBurnJob)item.Tag).FirstOrDefault() : _queue.Current;
            if (current == null)
            {
                if (_queue == null) _finalCommand.Clear();
                _preparedCommand = null;
                _copyCommand.Enabled = _finalCommand.TextLength > 0;
                return;
            }
            try
            {
                if (!ReferenceEquals(_previewJob, current) || _previewSession == null)
                {
                    _previewJob = current;
                    _previewSession = _processRunner.CreateSessionDirectory();
                }
                if (string.IsNullOrWhiteSpace(_executable.Text)) throw new InvalidOperationException("请选择 ImgBurn 程序。");
                _preparedCommand = _processRunner.PrepareCommand(current, ReadOptions(), _previewSession, allowMissingDrive: true);
                _finalCommand.Text = _preparedCommand.CommandLine;
                _copyCommand.Enabled = true;
            }
            catch (Exception ex)
            {
                _preparedCommand = null;
                _finalCommand.Text = ex.Message;
                _copyCommand.Enabled = false;
            }
        }

        internal static string ResolveSourceFolder(string root, string discName)
        {
            if (string.IsNullOrWhiteSpace(root)) throw new InvalidOperationException("请选择文件夹根目录。");
            if (root.Length == 2 && root[1] == ':') root += "\\";
            string fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string folder = Path.GetFullPath(Path.Combine(fullRoot, discName));
            if (!folder.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase) || string.Equals(folder, fullRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("光盘文件夹必须位于所选根目录内。");
            return folder;
        }

        private async void StartQueue_Click(object sender, EventArgs e)
        {
            if (_loopRunning) return;
            if (_queue == null)
            {
                try
                {
                    if (!File.Exists(_executable.Text.Trim())) throw new InvalidOperationException("请选择有效的 ImgBurn.exe。");
                    if (_drive.SelectedItem == null) throw new InvalidOperationException("请选择刻录机盘符。");
                    var jobs = _jobs.CheckedItems.Cast<ListViewItem>().Select(item => (ImgBurnJob)item.Tag).ToList();
                    if (jobs.Count == 0) throw new InvalidOperationException("请勾选需要刻录的光盘。");
                    foreach (ImgBurnJob job in jobs)
                    {
                        job.SourceFolder = ResolveSourceFolder(_sourceRoot.Text, job.Name);
                        if (!Directory.Exists(job.SourceFolder))
                            throw new DirectoryNotFoundException("找不到光盘文件夹，请检查输出位置、挂载范围或取消勾选该光盘。" + Environment.NewLine + job.SourceFolder);
                        if (!Directory.EnumerateFileSystemEntries(job.SourceFolder).Any())
                            throw new InvalidOperationException("光盘文件夹为空。" + Environment.NewLine + job.SourceFolder);
                    }
                    _queue = new ImgBurnQueue(jobs, _processRunner);
                }
                catch (Exception ex) { _status.Text = ex.Message; return; }
            }
            if (_queue.Current == null) return;
            SaveOptions();
            _armed = true;
            _status.Text = _autoStart.Checked ? "将打开 ImgBurn 等待放入光盘，准备就绪后自动开始刻录。"
                : "请放入上方名称对应的空白光盘，再点击“开始当前光盘”。";
            UpdateState();
            if (_autoStart.Checked) await BurnNextAsync();
        }

        private async Task BurnNextAsync()
        {
            if (_loopRunning || !_armed || _queue == null || _queue.Current == null) return;
            _loopRunning = true;
            try
            {
                do
                {
                    string name = _queue.Current.GetDiscName(_appendTimestamp.Checked);
                    UpdateCommandPreview();
                    if (_preparedCommand == null)
                    {
                        _armed = false;
                        _status.Text = "无法生成执行命令。" + _finalCommand.Text;
                        break;
                    }
                    var options = ReadOptions();
                    options.PreparedCommand = _preparedCommand;
                    SaveOptions();
                    Task<ImgBurnResult> task = _queue.BurnCurrentAsync(options);
                    _status.Text = "正在处理“" + name + "”。ImgBurn 会等待光盘就绪，并显示刻录进度。";
                    UpdateState();
                    ImgBurnResult result = await task;
                    _previewJob = null;
                    _lastLog = result.LogPath;
                    _status.Text = "“" + name + "”" + result.Message;
                    if (!string.IsNullOrEmpty(_lastLog)) _status.AppendText(Environment.NewLine + "日志文件 " + _lastLog);
                    if (!result.Succeeded) { _armed = false; break; }
                    if (_queue.Current == null)
                    {
                        _armed = false;
                        _status.AppendText(Environment.NewLine + "所选光盘全部完成。");
                        break;
                    }
                    if (!_armed) _status.AppendText(Environment.NewLine + "队列已暂停。");
                    else if (!_autoStart.Checked) _status.AppendText(Environment.NewLine + "请换盘，再点击“开始当前光盘”。");
                    UpdateState();
                } while (_armed && _autoStart.Checked);
            }
            finally { _loopRunning = false; UpdateState(); }
        }

        private void SaveOptions()
        {
            _settings.ImgBurnExePath = _executable.Text.Trim();
            _settings.ImgBurnDrive = _drive.SelectedItem as string ?? string.Empty;
            _settings.ImgBurnAutoStart = _autoStart.Checked;
            _settings.ImgBurnEject = _eject.Checked;
            _settings.ImgBurnVerify = _verify.Checked;
            _settings.ImgBurnAppendTimestamp = _appendTimestamp.Checked;
            _settings.ImgBurnArgumentTemplate = _argumentTemplate.Text;
        }

        private void Dialog_FormClosing(object sender, FormClosingEventArgs e)
        {
            if (_loopRunning)
            {
                _armed = false;
                e.Cancel = true;
                _status.Text = "ImgBurn 尚未退出，当前任务结束后队列会暂停。如需中止，请先在 ImgBurn 中操作，再关闭辅助窗口。";
                return;
            }
            SaveOptions();
        }

        private void UpdateState()
        {
            bool burning = _queue != null && _queue.IsBurning;
            bool canConfigureSource = _queue == null;
            _executable.Enabled = _browseExecutable.Enabled = _drive.Enabled = _refreshDrive.Enabled = !burning;
            _useVirtualDisk.Enabled = canConfigureSource && !string.IsNullOrWhiteSpace(_mountedRoot);
            _sourceRoot.ReadOnly = !canConfigureSource || _useVirtualDisk.Checked;
            _browseSource.Enabled = canConfigureSource && !_useVirtualDisk.Checked;
            _autoStart.Enabled = _eject.Enabled = _verify.Enabled = !burning;
            _appendTimestamp.Enabled = canConfigureSource;
            _argumentTemplate.ReadOnly = burning;
            _resetCommand.Enabled = !burning;
            _startQueue.Enabled = !burning && !_armed && (_queue == null ? _jobs.CheckedItems.Count > 0 : _queue.Current != null);
            _startQueue.Text = _queue == null ? "启动队列" : "继续队列";
            _startDisc.Enabled = _armed && !burning && _queue != null && _queue.Current != null;
            _pause.Enabled = _armed;
            _close.Enabled = !_loopRunning;
            _openLog.Enabled = !string.IsNullOrEmpty(_lastLog) && File.Exists(_lastLog);
            ImgBurnJob current = _queue == null ? _jobs.CheckedItems.Cast<ListViewItem>().Select(item => (ImgBurnJob)item.Tag).FirstOrDefault() : _queue.Current;
            int total = _queue == null ? _jobs.CheckedItems.Count : _queue.Jobs.Count;
            _nextDisc.Text = current == null ? (_queue != null ? "所选光盘全部完成" : "请勾选要刻录的光盘")
                : string.Format("{0} / {1}  请放入光盘  {2}", (_queue == null ? 0 : _queue.CompletedCount) + 1, total, current.GetDiscName(_appendTimestamp.Checked));
            Text = current == null ? "ImgBurn 批量刻录辅助" : "ImgBurn · " + current.GetDiscName(_appendTimestamp.Checked);
            foreach (ListViewItem item in _jobs.Items)
            {
                var job = (ImgBurnJob)item.Tag;
                item.Text = job.GetDiscName(_appendTimestamp.Checked);
                item.SubItems[1].Text = job.State == ImgBurnJobState.Completed ? "已完成" : job.State == ImgBurnJobState.Burning ? "刻录 / 等待放盘"
                    : job.State == ImgBurnJobState.Failed ? "失败，等待重试" : item.Checked ? "待刻录" : "未加入队列";
                item.ForeColor = job.State == ImgBurnJobState.Completed ? Color.DarkGreen : job.State == ImgBurnJobState.Failed ? Color.Firebrick : SystemColors.WindowText;
            }
            UpdateCommandPreview();
        }
    }
}
