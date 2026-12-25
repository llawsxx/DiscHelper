using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace DiscHelper
{
    internal sealed class Mp4SegmentManifestDialog : Form
    {
        private readonly ListView _records = new ListView();
        private readonly Label _summary = new Label();
        private readonly Button _deleteSelected = new Button();
        private readonly Button _deleteUnused = new Button();
        private readonly Button _selectAll = new Button();
        private readonly Button _save = new Button();
        private readonly Dictionary<string, int> _currentSegments;
        private readonly List<Mp4SegmentManifest> _original;

        public bool HasChanges { get { return RemovedCount > 0; } }
        public int RemovedCount { get { return _original.Count - _records.Items.Count; } }
        public List<Mp4SegmentManifest> Manifests
        {
            get { return Settings.CloneMp4Manifests(_records.Items.Cast<ListViewItem>().Select(item => (Mp4SegmentManifest)item.Tag)); }
        }

        public Mp4SegmentManifestDialog(IEnumerable<Mp4SegmentManifest> manifests, IEnumerable<PersistedDiscItem> discs)
        {
            _original = Settings.CloneMp4Manifests(manifests);
            _currentSegments = Mp4SegmentCatalog.Groups(discs).ToDictionary(group => group.Key,
                group => group.Count(), StringComparer.OrdinalIgnoreCase);
            Text = "MP4/MOV 分段清单管理";
            ShowIcon = false;
            StartPosition = FormStartPosition.CenterParent;
            Font = new Font("微软雅黑", 9F);
            AutoScaleMode = AutoScaleMode.Font;
            ClientSize = new Size(940, 510);
            MinimumSize = new Size(760, 390);

            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 1, RowCount = 4
            };
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 58));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
            layout.Controls.Add(new Label
            {
                Dock = DockStyle.Fill,
                Text = "可多选删除记录，或清理当前光盘列表已不再使用的记录。点击“保存并关闭”生效。\r\n删除后不会自动从历史恢复。配置撤回仍可恢复旧记录，历史快照可能继续保留这些信息。"
            }, 0, 0);
            Controls.Add(layout);

            _records.Dock = DockStyle.Fill;
            _records.View = View.Details;
            _records.FullRowSelect = true;
            _records.MultiSelect = true;
            _records.HideSelection = false;
            _records.GridLines = true;
            _records.ShowItemToolTips = true;
            _records.Columns.Add("目标名称", 230);
            _records.Columns.Add("清单分段数", 90);
            _records.Columns.Add("原文件字节数", 130);
            _records.Columns.Add("当前分段数", 90);
            _records.Columns.Add("原文件路径", 340);
            foreach (Mp4SegmentManifest manifest in _original)
            {
                int count = CurrentSegmentCount(manifest);
                _records.Items.Add(new ListViewItem(new[]
                {
                    manifest.DestinationName ?? "", (manifest.Segments == null ? 0 : manifest.Segments.Count).ToString(),
                    manifest.OriginalLength.ToString("N0"), count == 0 ? "未使用" : count.ToString(), manifest.SourcePath ?? ""
                }) { Tag = manifest, ToolTipText = manifest.SourcePath });
            }
            _records.SelectedIndexChanged += (sender, args) => UpdateState();
            _records.KeyDown += (sender, args) =>
            {
                if (args.Control && args.KeyCode == Keys.A)
                {
                    SelectAll();
                    args.SuppressKeyPress = true;
                }
                else if (args.KeyCode == Keys.Delete)
                {
                    DeleteSelected();
                    args.SuppressKeyPress = true;
                }
            };
            layout.Controls.Add(_records, 0, 1);
            _summary.Dock = DockStyle.Fill;
            _summary.TextAlign = ContentAlignment.MiddleLeft;
            layout.Controls.Add(_summary, 0, 2);

            var actions = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
            actions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            actions.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 230));
            var deleteActions = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
            _selectAll.Text = "全选";
            _selectAll.Width = 65;
            _selectAll.Click += (sender, args) => SelectAll();
            _deleteSelected.Text = "删除选中";
            _deleteSelected.Width = 95;
            _deleteSelected.Click += (sender, args) => DeleteSelected();
            _deleteUnused.Text = "清理未使用";
            _deleteUnused.Width = 110;
            _deleteUnused.Click += (sender, args) => RemoveRecords(_records.Items.Cast<ListViewItem>()
                .Where(item => CurrentSegmentCount((Mp4SegmentManifest)item.Tag) == 0).ToList());
            deleteActions.Controls.AddRange(new Control[] { _selectAll, _deleteSelected, _deleteUnused });
            actions.Controls.Add(deleteActions, 0, 0);
            var finishActions = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, WrapContents = false
            };
            var cancel = new Button { Text = "取消", Width = 75, DialogResult = DialogResult.Cancel };
            _save.Text = "保存并关闭";
            _save.Width = 125;
            _save.Click += Save_Click;
            finishActions.Controls.AddRange(new Control[] { cancel, _save });
            actions.Controls.Add(finishActions, 1, 0);
            layout.Controls.Add(actions, 0, 3);
            CancelButton = cancel;
            UpdateState();
        }

        private int CurrentSegmentCount(Mp4SegmentManifest manifest)
        {
            int count;
            string key = Mp4SegmentCatalog.Key(manifest.SourcePath, manifest.DestinationName);
            return key != null && _currentSegments.TryGetValue(key, out count) ? count : 0;
        }

        private void SelectAll()
        {
            foreach (ListViewItem item in _records.Items) item.Selected = true;
            _records.Focus();
            UpdateState();
        }

        private void DeleteSelected()
        {
            RemoveRecords(_records.SelectedItems.Cast<ListViewItem>().ToList());
        }

        private void RemoveRecords(IEnumerable<ListViewItem> records)
        {
            _records.BeginUpdate();
            try { foreach (ListViewItem item in records) _records.Items.Remove(item); }
            finally { _records.EndUpdate(); }
            UpdateState();
        }

        private void UpdateState()
        {
            int unused = _records.Items.Cast<ListViewItem>().Count(item => CurrentSegmentCount((Mp4SegmentManifest)item.Tag) == 0);
            _summary.Text = "剩余 " + _records.Items.Count + " 条，其中 " + unused + " 条未使用，待删除 " + RemovedCount + " 条。";
            _deleteSelected.Enabled = _records.SelectedItems.Count > 0;
            _deleteUnused.Enabled = unused > 0;
            _selectAll.Enabled = _records.Items.Count > 0;
            _save.Enabled = HasChanges;
        }

        private void Save_Click(object sender, EventArgs args)
        {
            var remaining = new HashSet<Mp4SegmentManifest>(_records.Items.Cast<ListViewItem>().Select(item => (Mp4SegmentManifest)item.Tag));
            int inUse = _original.Count(manifest => !remaining.Contains(manifest) && CurrentSegmentCount(manifest) > 0);
            if (inUse > 0 && MessageBox.Show(this,
                "将删除当前仍有分段的 " + inUse + " 条清单。若当前分段不完整，之后将无法生成对应的 MP4/MOV 独立头。\r\n" +
                "可通过撤回配置恢复清单，重新完整分配也会记录新的清单。继续删除并保存吗？",
                "删除正在使用的清单", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            DialogResult = DialogResult.OK;
            Close();
        }
    }
}
