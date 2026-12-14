namespace AppDataRebuilder
{
    /// <summary>展示 ML 候选目录，让用户确认后再加入“匹配到的目录”。</summary>
    internal sealed class MlCandidateWindow : Form
    {
        private readonly CheckedListBox _candidateList;

        private MlCandidateWindow(IReadOnlyList<MlDirectoryCandidate> candidates)
        {
            Text = "目录识别候选";
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            ClientSize = new Size(720, 440);
            MinimumSize = new Size(520, 300);
            Font = SystemFonts.MessageBoxFont;

            var hint = new Label
            {
                Dock = DockStyle.Top,
                Height = 56,
                Padding = new Padding(12, 10, 12, 6),
                Text = "以下目录由目录识别模型推荐，请勾选要加入“匹配到的目录”的项目。",
            };

            _candidateList = new CheckedListBox
            {
                Dock = DockStyle.Fill,
                CheckOnClick = true,
                IntegralHeight = false,
                HorizontalScrollbar = true,
            };

            var bottom = new Panel
            {
                Dock = DockStyle.Bottom,
                Height = 52,
                Padding = new Padding(8),
            };

            var accept = new Button
            {
                Text = "加入选中目录",
                DialogResult = DialogResult.OK,
                Width = 120,
                Height = 32,
                Anchor = AnchorStyles.Right | AnchorStyles.Top,
                Location = new Point(ClientSize.Width - 248, 10),
            };

            var cancel = new Button
            {
                Text = "取消",
                DialogResult = DialogResult.Cancel,
                Width = 80,
                Height = 32,
                Anchor = AnchorStyles.Right | AnchorStyles.Top,
                Location = new Point(ClientSize.Width - 120, 10),
            };

            bottom.Controls.Add(accept);
            bottom.Controls.Add(cancel);

            Controls.Add(_candidateList);
            Controls.Add(hint);
            Controls.Add(bottom);

            AcceptButton = accept;
            CancelButton = cancel;

            foreach (var candidate in candidates)
            {
                var index = _candidateList.Items.Add(candidate);
                _candidateList.SetItemChecked(index, true);
            }
        }

        public IReadOnlyList<MlDirectoryCandidate> SelectedCandidates
            => _candidateList.CheckedItems
                .Cast<MlDirectoryCandidate>()
                .ToList();

        public static IReadOnlyList<MlDirectoryCandidate>? Show(
            IWin32Window owner,
            IReadOnlyList<MlDirectoryCandidate> candidates)
        {
            if (candidates.Count == 0)
                return Array.Empty<MlDirectoryCandidate>();

            using var window = new MlCandidateWindow(candidates);
            return window.ShowDialog(owner) == DialogResult.OK
                ? window.SelectedCandidates
                : null;
        }
    }
}
