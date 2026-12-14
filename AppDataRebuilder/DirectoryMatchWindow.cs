namespace AppDataRebuilder
{
    /// <summary>
    /// 自动查找结果窗口：输入框既可作为扫描根，也可作为待添加目录；
    /// 左侧按钮执行 ML 表层扫描和 radarlist 重新匹配，右侧按钮添加目录。
    /// </summary>
    internal sealed class DirectoryMatchWindow : Form
    {
        private const double MlCandidateThreshold = DirectoryMlpModel.CandidateThreshold;
        private const int MlCandidateLimit = 60;

        private readonly MainWindow _owner;
        private readonly string[] _rootDirectories;
        private readonly string[] _radarEntries;
        private readonly ListView _resultList;
        private readonly Label _statusLabel;
        private readonly TextBox _directoryInput;
        private readonly Button _mlScanButton;
        private readonly Button _rematchButton;
        private readonly Button _addButton;
        private readonly List<MlDirectoryCandidate> _radarResults = new();
        private readonly List<MlDirectoryCandidate> _mlResults = new();

        private CancellationTokenSource? _cancellation;
        private bool _busy;

        public DirectoryMatchWindow(
            MainWindow owner,
            IReadOnlyList<string> rootDirectories,
            IReadOnlyList<string> radarEntries)
        {
            _owner = owner;
            _rootDirectories = rootDirectories.ToArray();
            _radarEntries = radarEntries.ToArray();

            Text = "目录自动查找";
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.Sizable;
            SizeGripStyle = SizeGripStyle.Show;
            MaximizeBox = true;
            MinimizeBox = false;
            ShowInTaskbar = false;
            ClientSize = new Size(800, 480);
            MinimumSize = new Size(620, 340);
            Font = SystemFonts.MessageBoxFont;

            _resultList = new ListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                CheckBoxes = true,
                FullRowSelect = true,
                GridLines = true,
                HideSelection = false,
                MultiSelect = true,
            };
            _resultList.Columns.Add("目录", 560);
            _resultList.Columns.Add("来源", 90);
            _resultList.Columns.Add("置信度", 80);

            var bottom = new TableLayoutPanel
            {
                Dock = DockStyle.Bottom,
                Height = 58,
                ColumnCount = 5,
                RowCount = 1,
                Padding = new Padding(8, 8, 8, 8),
            };
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            _directoryInput = new TextBox
            {
                Width = 238,
                Height = 26,
                Margin = new Padding(0, 3, 8, 0),
                PlaceholderText = "输入或选择即将处理的目录",
            };
            _mlScanButton = CreateButton("通过机械学习扫描", 150);
            _rematchButton = CreateButton("重新匹配目录", 112);
            _addButton = CreateButton("添加到目录", 104);

            _statusLabel = new Label
            {
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                AutoSize = false,
                Padding = new Padding(12, 0, 8, 0),
                Text = "正在读取 radarlist 目录…",
            };

            bottom.Controls.Add(_directoryInput, 0, 0);
            bottom.Controls.Add(_mlScanButton, 1, 0);
            bottom.Controls.Add(_rematchButton, 2, 0);
            bottom.Controls.Add(_statusLabel, 3, 0);
            bottom.Controls.Add(_addButton, 4, 0);

            Controls.Add(_resultList);
            Controls.Add(bottom);

            _mlScanButton.Click += async (_, _) => await ScanMlAsync();
            _rematchButton.Click += async (_, _) => await ReMatchAsync();
            _addButton.Click += AddSelectedDirectories;
            _resultList.SelectedIndexChanged += (_, _) => FillDirectoryInputFromSelection();

            Shown += async (_, _) => await ScanRadarAsync();
            FormClosing += (_, _) => _cancellation?.Cancel();
            FormClosed += (_, _) =>
            {
                _cancellation?.Dispose();
                _cancellation = null;
            };
        }

        private static Button CreateButton(string text, int width)
        {
            return new Button
            {
                Text = text,
                AutoSize = false,
                Width = width,
                Height = 32,
                Margin = new Padding(0, 0, 8, 0),
            };
        }

        private async Task ScanRadarAsync(bool clearAll = false)
        {
            if (_busy)
                return;

            _cancellation?.Dispose();
            _cancellation = new CancellationTokenSource();
            var cancellationToken = _cancellation.Token;

            if (clearAll)
                _mlResults.Clear();

            _radarResults.Clear();
            SetBusy(true, _radarEntries.Length == 0
                ? "radarlist 为空，可尝试通过机械学习扫描"
                : "正在扫描 radarlist 目录…");

            var ownerBusy = _radarEntries.Length > 0;
            string? resultMessage = null;
            if (ownerBusy)
                _owner.BeginBackgroundTask("正在扫描 radarlist 目录…");

            try
            {
                var scanRoots = GetScanRoots();
                if (_radarEntries.Length > 0)
                {
                    var matches = await Task.Run(
                        () => ScanRadarMatches(scanRoots, _radarEntries, cancellationToken),
                        cancellationToken);
                    _radarResults.AddRange(matches);
                }

                if (IsDisposed)
                    return;

                RefreshList();
                FillDirectoryInputFromResults();
                resultMessage = _radarEntries.Length == 0
                    ? "radarlist 为空，可尝试通过机械学习扫描"
                    : $"radarlist 找到 {_radarResults.Count} 个目录";
                _statusLabel.Text = resultMessage;
            }
            catch (OperationCanceledException)
            {
                // 窗口关闭时忽略。
            }
            catch (Exception ex)
            {
                resultMessage = "扫描目录失败：" + ex.Message;
                _statusLabel.Text = resultMessage;
            }
            finally
            {
                SetBusy(false, _statusLabel.Text);
                if (ownerBusy)
                    _owner.EndBackgroundTask();
                if (!IsDisposed && resultMessage is not null)
                    _owner.ShowTemporaryStatus(resultMessage, false, 5000);
            }
        }

        private async Task ScanMlAsync()
        {
            if (_busy)
                return;

            _cancellation?.Dispose();
            _cancellation = new CancellationTokenSource();
            var cancellationToken = _cancellation.Token;

            SetBusy(true, "正在准备目录识别模型…");
            _owner.BeginBackgroundTask("正在准备目录识别模型…");
            string? resultMessage = null;
            try
            {
                var model = await _owner.GetDirectoryMlpModelAsync();
                if (IsDisposed)
                    return;

                if (model is null)
                {
                    resultMessage = string.IsNullOrWhiteSpace(_owner.MlModelError)
                        ? "目录识别模型不可用"
                        : "目录识别模型训练失败";
                    _statusLabel.Text = resultMessage;
                    return;
                }

                _statusLabel.Text = "正在扫描表层目录…";
                var scanRoots = GetScanRoots();
                var matches = await Task.Run(
                    () => ScanMlSurface(scanRoots, model, cancellationToken),
                    cancellationToken);
                if (IsDisposed)
                    return;

                _mlResults.Clear();
                _mlResults.AddRange(matches);
                RefreshList();
                FillDirectoryInputFromResults();
                resultMessage = $"机械学习找到 {_mlResults.Count} 个候选目录";
                _statusLabel.Text = resultMessage;
            }
            catch (OperationCanceledException)
            {
                // 窗口关闭时忽略。
            }
            catch (Exception ex)
            {
                resultMessage = "机械学习扫描失败：" + ex.Message;
                _statusLabel.Text = resultMessage;
            }
            finally
            {
                SetBusy(false, _statusLabel.Text);
                _owner.EndBackgroundTask();
                if (!IsDisposed && resultMessage is not null)
                    _owner.ShowTemporaryStatus(resultMessage, false, 5000);
            }
        }

        private async Task ReMatchAsync()
        {
            if (_busy)
                return;

            _radarResults.Clear();
            _mlResults.Clear();
            RefreshList();
            await ScanRadarAsync(clearAll: true);
        }

        private void AddSelectedDirectories(object? sender, EventArgs e)
        {
            var selected = new List<string>();
            var inputPath = _directoryInput.Text.Trim().Trim('"');
            if (Directory.Exists(inputPath))
                selected.Add(inputPath);

            selected.AddRange(_resultList.CheckedItems
                .Cast<ListViewItem>()
                .Select(item => (item.Tag as MlDirectoryCandidate)?.DirectoryPath)
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(path => path!));

            selected = selected
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (selected.Count == 0)
            {
                _statusLabel.Text = "请先勾选目录或输入有效目录";
                return;
            }

            _owner.AddMatchedDirectories(selected);
            Close();
        }

        private IReadOnlyList<string> GetScanRoots()
        {
            var inputPath = _directoryInput.Text.Trim().Trim('"');
            if (!string.IsNullOrWhiteSpace(inputPath) && Directory.Exists(inputPath))
                return new[] { inputPath };

            return _rootDirectories;
        }

        private void FillDirectoryInputFromResults()
        {
            if (_resultList.Items.Count == 0)
                return;

            var candidate = _resultList.Items[0].Tag as MlDirectoryCandidate;
            if (candidate is not null && Directory.Exists(candidate.DirectoryPath))
                _directoryInput.Text = candidate.DirectoryPath;
        }

        private void FillDirectoryInputFromSelection()
        {
            if (_resultList.SelectedItems.Count == 0)
                return;

            var candidate = _resultList.SelectedItems[0].Tag as MlDirectoryCandidate;
            if (candidate is not null)
                _directoryInput.Text = candidate.DirectoryPath;
        }

        private void SetBusy(bool busy, string message)
        {
            if (IsDisposed)
                return;

            _busy = busy;
            _directoryInput.Enabled = !busy;
            _mlScanButton.Enabled = !busy;
            _rematchButton.Enabled = !busy;
            _addButton.Enabled = !busy;
            _statusLabel.Text = message;
            UseWaitCursor = busy;
        }

        private void RefreshList()
        {
            var wasEmpty = _resultList.Items.Count == 0;
            var previousPaths = _resultList.Items
                .Cast<ListViewItem>()
                .Select(item => (item.Tag as MlDirectoryCandidate)?.DirectoryPath)
                .Where(path => path is not null)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var checkedPaths = _resultList.CheckedItems
                .Cast<ListViewItem>()
                .Select(item => (item.Tag as MlDirectoryCandidate)?.DirectoryPath)
                .Where(path => path is not null)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            _resultList.BeginUpdate();
            try
            {
                _resultList.Items.Clear();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var candidate in _radarResults.Concat(_mlResults))
                {
                    if (!seen.Add(candidate.DirectoryPath))
                        continue;

                    var item = new ListViewItem(candidate.DirectoryPath)
                    {
                        Tag = candidate,
                        Checked = wasEmpty
                            || !previousPaths.Contains(candidate.DirectoryPath)
                            || checkedPaths.Contains(candidate.DirectoryPath),
                    };
                    item.SubItems.Add(candidate.MatchedByRadar ? "radarlist" : "机械学习");
                    item.SubItems.Add(candidate.Score.ToString("P0"));
                    _resultList.Items.Add(item);
                }
            }
            finally
            {
                _resultList.EndUpdate();
            }
        }

        private static List<MlDirectoryCandidate> ScanRadarMatches(
            IReadOnlyList<string> roots,
            IReadOnlyList<string> entries,
            CancellationToken cancellationToken)
        {
            var results = new List<MlDirectoryCandidate>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var root in roots)
            {
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                    continue;

                var rootName = Path.GetFileName(root);
                if (!string.IsNullOrWhiteSpace(rootName)
                    && MainWindow.IsRadarMatch(root, rootName, entries)
                    && seen.Add(root))
                {
                    results.Add(new MlDirectoryCandidate(
                        root,
                        1.0,
                        1.0,
                        1.0,
                        matchedByRadar: true));
                }

                var pending = new Stack<string>();
                pending.Push(root);

                while (pending.Count > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var current = pending.Pop();

                    try
                    {
                        foreach (var directory in Directory.EnumerateDirectories(current))
                        {
                            cancellationToken.ThrowIfCancellationRequested();

                            var folderName = Path.GetFileName(directory);
                            if (MainWindow.IsRadarMatch(directory, folderName, entries)
                                && seen.Add(directory))
                            {
                                results.Add(new MlDirectoryCandidate(
                                    directory,
                                    1.0,
                                    1.0,
                                    1.0,
                                    matchedByRadar: true));
                            }

                            FileAttributes attributes;
                            try
                            {
                                attributes = File.GetAttributes(directory);
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                                continue;
                            }

                            if ((attributes & FileAttributes.ReparsePoint) == 0)
                                pending.Push(directory);
                        }
                    }
                    catch (UnauthorizedAccessException)
                    {
                        // 无权限目录跳过。
                    }
                    catch (IOException)
                    {
                        // 扫描中消失的目录跳过。
                    }
                    catch (System.Security.SecurityException)
                    {
                        // 安全策略拒绝访问，跳过。
                    }
                }
            }

            return results
                .OrderBy(candidate => candidate.DirectoryPath, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static List<MlDirectoryCandidate> ScanMlSurface(
            IReadOnlyList<string> roots,
            DirectoryMlpModel model,
            CancellationToken cancellationToken)
        {
            var results = new List<MlDirectoryCandidate>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var root in roots)
            {
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                    continue;

                var rootName = Path.GetFileName(root);
                if (!string.IsNullOrWhiteSpace(rootName) && seen.Add(root))
                {
                    var rootPrediction = model.PredictDirectory(root, rootName);
                    if (rootPrediction.Score >= MlCandidateThreshold)
                    {
                        results.Add(new MlDirectoryCandidate(
                            root,
                            rootPrediction.TextScore,
                            rootPrediction.MetadataScore,
                            rootPrediction.Score,
                            matchedByRadar: false));
                    }
                }

                IReadOnlyList<string> directories;
                try
                {
                    // 只读取 AppData\LocalLow 和 AppData\Roaming 的第一层目录。
                    directories = Directory.EnumerateDirectories(root)
                        .Take(2000)
                        .ToList();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                    or System.Security.SecurityException)
                {
                    continue;
                }

                foreach (var directory in directories)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var folderName = Path.GetFileName(directory);
                    if (string.IsNullOrWhiteSpace(folderName) || !seen.Add(directory))
                        continue;

                    var prediction = model.PredictDirectory(directory, folderName);
                    if (prediction.Score < MlCandidateThreshold)
                        continue;

                    results.Add(new MlDirectoryCandidate(
                        directory,
                        prediction.TextScore,
                        prediction.MetadataScore,
                        prediction.Score,
                        matchedByRadar: false));
                }
            }

            return results
                .OrderByDescending(candidate => candidate.Score)
                .ThenBy(candidate => candidate.DirectoryPath, StringComparer.OrdinalIgnoreCase)
                .GroupBy(candidate => Path.GetFileName(candidate.DirectoryPath), StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .Take(MlCandidateLimit)
                .ToList();
        }
    }
}
