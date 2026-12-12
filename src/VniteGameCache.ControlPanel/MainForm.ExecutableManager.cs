using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private void ShowManualRepairGuide(GameRow row)
    {
        var message =
            $"游戏：{row.Name}\n状态：{row.ManagedStatus} / {row.CacheStatus}\n问题：{row.Issue}\n\n" +
            "可直接双击这些列处理：\n" +
            "- 游戏根目录：目录存在时打开；不存在时重新选择目录。\n" +
            "- 启动程序 / 候选启动程序：选择真实 exe/bat。\n" +
            "- 缓存状态 / 缓存目录：目录存在时打开；未缓存时手动缓存。\n" +
            "- 启动快捷方式：打开快捷方式位置；缺失时请求重新接管。\n\n" +
            "是否现在为此游戏选择真实启动程序？";
        if (MessageBox.Show(this, message, "手动修复引导", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
        {
            ChooseExecutable(row);
        }
    }

    private void ChooseSourceRoot(GameRow row)
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "选择这个游戏新的本体根目录。目录确认后不会修改标题、封面、标签。",
            UseDescriptionForTitle = true,
            InitialDirectory = Directory.Exists(row.SourceRoot)
                ? row.SourceRoot
                : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
        };
        if (dialog.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(dialog.SelectedPath)) return;
        if (!HasExistingGameRecord(row))
        {
            var repairRow = row with { SourceRoot = dialog.SelectedPath };
            var detectedExecutable = DetectBestExecutable(dialog.SelectedPath, row.Name);
            if (string.IsNullOrWhiteSpace(detectedExecutable))
            {
                MessageBox.Show(this, "已选择新的游戏根目录，但未能自动确认启动程序。请继续选择真实 exe/bat。", "VGC 控制台", MessageBoxButtons.OK, MessageBoxIcon.Information);
                ChooseExecutable(repairRow);
                return;
            }

            UpsertManualExecutableSelection(repairRow, dialog.SelectedPath, detectedExecutable);
            return;
        }

        UpdateManagedGame(row.GameId, game =>
        {
            var executablePath = File.Exists(game.ExecutablePath) && IsPathUnder(game.ExecutablePath, dialog.SelectedPath)
                ? game.ExecutablePath
                : DetectBestExecutable(dialog.SelectedPath, row.Name);
            return game with
            {
                SourceRoot = dialog.SelectedPath,
                WorkingDirectory = !string.IsNullOrWhiteSpace(executablePath) ? Path.GetDirectoryName(executablePath) ?? dialog.SelectedPath : dialog.SelectedPath,
                ExecutablePath = executablePath,
                ExecutableRelativePath = TryRelative(dialog.SelectedPath, executablePath),
                WorkingDirectoryRelativePath = TryRelative(dialog.SelectedPath, !string.IsNullOrWhiteSpace(executablePath) ? Path.GetDirectoryName(executablePath) ?? dialog.SelectedPath : dialog.SelectedPath),
                CacheStatus = CacheStatus.NotCached,
                UpdatedUtc = DateTimeOffset.UtcNow
            };
        }, "已更新游戏根目录；下次启动会重新缓存。");
    }

    private void ChooseExecutable(GameRow row)
    {
        var initial = Directory.Exists(row.SourceRoot) ? row.SourceRoot : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        using var dialog = new OpenFileDialog
        {
            Title = "选择真实启动程序（exe 或 bat/cmd）",
            InitialDirectory = initial,
            Filter = "启动程序 (*.exe;*.bat;*.cmd)|*.exe;*.bat;*.cmd|所有文件 (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(dialog.FileName)) return;
        var sourceRoot = Directory.Exists(row.SourceRoot) && IsPathUnder(dialog.FileName, row.SourceRoot)
            ? row.SourceRoot
            : Path.GetDirectoryName(dialog.FileName) ?? row.SourceRoot;
        UpsertManualExecutableSelection(row, sourceRoot, dialog.FileName);
    }

    private void OpenExecutableManagerSelectedGame()
    {
        if (GetSelectedRow() is not { } row)
        {
            MessageBox.Show(this, "请先选择一个游戏。", "启动程序管理", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        OpenExecutableManager(row);
    }

    private void OpenExecutableManager(GameRow row)
    {
        if (string.IsNullOrWhiteSpace(row.GameId))
        {
            MessageBox.Show(this, "此 Vnite 条目缺少 Game ID，不能保存启动配置。", "启动程序管理", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        if (string.IsNullOrWhiteSpace(row.SourceRoot) || !Directory.Exists(row.SourceRoot))
        {
            MessageBox.Show(this, "游戏根目录不存在。请先双击“游戏根目录”重新选择。", "启动程序管理", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        try
        {
            var databaseOptions = new DatabaseOptions(VgcSettingsStore.ResolveDatabasePath());
            var factory = new SqliteConnectionFactory(databaseOptions);
            new MigrationRunner(factory).Initialize();
            var repository = new GameRepository(factory);
            var existing = repository.GetById(row.GameId) ?? repository.GetByVniteGameId(row.VniteId) ?? repository.GetByVniteGameId(row.GameId);
            var settings = VgcSettingsStore.LoadRequired();
            var previewGame = existing ?? new GameRecord
            {
                GameId = row.GameId,
                VniteGameId = string.IsNullOrWhiteSpace(row.VniteId) ? row.GameId : row.VniteId,
                DisplayName = string.IsNullOrWhiteSpace(row.Name) ? Path.GetFileName(row.SourceRoot) : row.Name,
                SourceRoot = row.SourceRoot,
                CacheRoot = BuildCacheRoot(settings.DefaultCacheRoot, row.SourceRoot, row.GameId),
                ExecutablePath = string.IsNullOrWhiteSpace(row.ExecutablePath) ? row.SourceRoot : row.ExecutablePath,
                WorkingDirectory = row.SourceRoot,
                ManagementIntent = ManagementIntent.Unmanaged,
                CacheStatus = CacheStatus.NotCached
            };

            var scanner = new LaunchCandidateScanner();
            var candidates = scanner.Scan(previewGame).ToList();
            if (existing is not null)
            {
                new LaunchCandidateRepository(factory).ReplaceForGame(existing.GameId, candidates);
            }

            using var form = CreateExecutableManagerForm(row, previewGame, candidates, scanner, launchAfterSave: false);
            form.ShowDialog(this);
        }
        catch (Exception error)
        {
            MessageBox.Show(this, $"打开启动程序管理失败：{error.Message}", "启动程序管理", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private Form CreateExecutableManagerForm(GameRow row, GameRecord previewGame, List<GameLaunchCandidateRecord> candidates, LaunchCandidateScanner scanner, bool launchAfterSave)
    {
        var form = new Form
        {
            Text = $"启动程序管理 - {row.Name}",
            Width = 980,
            Height = 620,
            StartPosition = FormStartPosition.CenterParent,
            MinimizeBox = false,
            MaximizeBox = true
        };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3, ColumnCount = 1, Padding = new Padding(10) };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 120));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var preview = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            Font = new Font("Consolas", 9)
        };
        var grid = new DataGridView
        {
            Dock = DockStyle.Fill,
            ReadOnly = true,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            AutoGenerateColumns = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            MultiSelect = false,
            RowHeadersVisible = false
        };
        AddCandidateColumn(grid, nameof(LaunchCandidateDisplayRow.DefaultMark), "默认", 50);
        AddCandidateColumn(grid, nameof(LaunchCandidateDisplayRow.FileName), "文件", 220);
        AddCandidateColumn(grid, nameof(LaunchCandidateDisplayRow.Role), "类型", 110);
        AddCandidateColumn(grid, nameof(LaunchCandidateDisplayRow.Score), "评分", 70);
        AddCandidateColumn(grid, nameof(LaunchCandidateDisplayRow.Confidence), "置信度", 80);
        AddCandidateColumn(grid, nameof(LaunchCandidateDisplayRow.Status), "状态", 120);
        AddCandidateColumn(grid, nameof(LaunchCandidateDisplayRow.RelativePath), "相对路径", 360);
        var rows = BuildLaunchCandidateRows(candidates);
        grid.DataSource = rows;

        void UpdatePreview()
        {
            var candidate = SelectedCandidate(grid) ?? candidates.FirstOrDefault();
            preview.Text = FormatEffectiveLaunchPlan(scanner.BuildPreview(previewGame, candidate));
        }

        grid.SelectionChanged += (_, _) => UpdatePreview();
        grid.CellDoubleClick += (_, _) => SaveCandidateFromManager(row, previewGame, candidates, grid, startAfterSave: false);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight, AutoSize = true };
        buttons.Controls.Add(CreateButton("只读验证", (_, _) => ValidateSelectedLaunchCandidate(previewGame, grid)));
        buttons.Controls.Add(CreateButton("设为默认", (_, _) => SaveCandidateFromManager(row, previewGame, candidates, grid, startAfterSave: false)));
        buttons.Controls.Add(CreateButton("保存并测试启动", (_, _) => SaveCandidateFromManager(row, previewGame, candidates, grid, startAfterSave: true)));
        buttons.Controls.Add(CreateButton("手动选择文件", (_, _) => { form.Close(); ChooseExecutable(row); }));
        buttons.Controls.Add(CreateButton("打开游戏根目录", (_, _) => OpenFolder(row.SourceRoot)));
        buttons.Controls.Add(CreateButton("关闭", (_, _) => form.Close()));
        layout.Controls.Add(preview, 0, 0);
        layout.Controls.Add(grid, 0, 1);
        layout.Controls.Add(buttons, 0, 2);
        form.Controls.Add(layout);
        if (rows.Count > 0) grid.Rows[0].Selected = true;
        UpdatePreview();
        return form;
    }

    private static void AddCandidateColumn(DataGridView grid, string propertyName, string headerText, int width)
    {
        grid.Columns.Add(new DataGridViewTextBoxColumn
        {
            DataPropertyName = propertyName,
            HeaderText = headerText,
            Name = propertyName,
            Width = width,
            SortMode = DataGridViewColumnSortMode.Automatic
        });
    }

    private static List<LaunchCandidateDisplayRow> BuildLaunchCandidateRows(IEnumerable<GameLaunchCandidateRecord> candidates) => candidates
        .Select(candidate => new LaunchCandidateDisplayRow(
            candidate.IsPrimary ? "✓" : "",
            Path.GetFileName(candidate.RelativePath),
            TranslateLaunchCandidateRole(candidate.CandidateRole),
            candidate.Score,
            $"{candidate.Confidence}%",
            TranslateLaunchCandidateTestStatus(candidate.LastTestStatus),
            candidate.RelativePath,
            candidate))
        .ToList();

    private static GameLaunchCandidateRecord? SelectedCandidate(DataGridView grid)
    {
        if (grid.CurrentRow?.DataBoundItem is LaunchCandidateDisplayRow current) return current.Candidate;
        return grid.SelectedRows.Cast<DataGridViewRow>().Select(item => item.DataBoundItem).OfType<LaunchCandidateDisplayRow>().FirstOrDefault()?.Candidate;
    }

    private void ValidateSelectedLaunchCandidate(GameRecord game, DataGridView grid)
    {
        var candidate = SelectedCandidate(grid);
        if (candidate is null)
        {
            MessageBox.Show(this, "没有可验证的候选。", "只读验证", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var path = LaunchCandidateScanner.ResolveAbsolutePath(game, candidate);
        var messages = new List<string>
        {
            $"候选：{candidate.RelativePath}",
            $"类型：{TranslateLaunchCandidateRole(candidate.CandidateRole)}",
            $"评分：{candidate.Score}，置信度：{candidate.Confidence}%"
        };
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) messages.Add("结果：文件不存在或路径越界。");
        else if (candidate.LastTestStatus == LaunchCandidateTestStatus.HardBlocked) messages.Add($"结果：被安全规则阻止。{candidate.ExclusionReasonsJson}");
        else messages.Add($"结果：路径有效，位于游戏根目录内。{Environment.NewLine}绝对路径：{path}");
        MessageBox.Show(this, string.Join(Environment.NewLine, messages), "只读验证", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void SaveCandidateFromManager(GameRow row, GameRecord previewGame, List<GameLaunchCandidateRecord> candidates, DataGridView grid, bool startAfterSave)
    {
        var candidate = SelectedCandidate(grid);
        if (candidate is null)
        {
            MessageBox.Show(this, "请先选择一个启动候选。", "启动程序管理", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        if (candidate.LastTestStatus == LaunchCandidateTestStatus.HardBlocked)
        {
            MessageBox.Show(this, "此候选被安全规则阻止，不能设为默认。请手动选择确认过的启动程序。", "启动程序管理", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var executablePath = LaunchCandidateScanner.ResolveAbsolutePath(previewGame, candidate);
        if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
        {
            MessageBox.Show(this, "候选文件不存在或不在游戏根目录内。", "启动程序管理", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        try
        {
            var mode = LaunchCandidateScanner.ToLaunchMode(candidate, previewGame.LaunchModeOverride);
            var saved = SaveManualExecutableSelection(row, previewGame.SourceRoot, executablePath, mode);
            var marked = candidates
                .Select(item => item.CandidateId == candidate.CandidateId
                    ? item with { GameId = saved.GameId, IsPrimary = true, UserConfirmed = true, LastTestStatus = LaunchCandidateTestStatus.ReadOnlyValid, LastTestUtc = DateTimeOffset.UtcNow, UpdatedUtc = DateTimeOffset.UtcNow }
                    : item with { GameId = saved.GameId, IsPrimary = false })
                .ToList();
            var databaseOptions = new DatabaseOptions(VgcSettingsStore.ResolveDatabasePath());
            var factory = new SqliteConnectionFactory(databaseOptions);
            new LaunchCandidateRepository(factory).ReplaceForGame(saved.GameId, marked);
            WriteAdoptRequest([saved.VniteGameId ?? saved.GameId], 1);
            RecordOperation("executable_manager_select", saved.GameId, [row], $"已保存默认启动候选：{candidate.RelativePath}，模式：{TranslateLaunchModeOverride(mode)}", []);
            MessageBox.Show(this, "已保存启动候选，并写入接管请求。Vnite 插件处理后将通过 Wrapper 启动。", "启动程序管理", MessageBoxButtons.OK, MessageBoxIcon.Information);
            LoadStatus();
            if (startAfterSave) LaunchGameById(saved.GameId);
        }
        catch (Exception error)
        {
            MessageBox.Show(this, $"保存启动候选失败：{error.Message}", "启动程序管理", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private static string FormatEffectiveLaunchPlan(EffectiveLaunchPlanPreview plan)
    {
        var warnings = plan.Warnings.Count == 0 ? "无" : string.Join("；", plan.Warnings);
        return string.Join(Environment.NewLine + Environment.NewLine,
            "当前有效启动计划（只读预览）",
            $"Wrapper 参数：{plan.WrapperArguments}",
            $"候选相对路径：{plan.CandidateRelativePath}",
            $"候选类型：{TranslateLaunchCandidateRole(plan.CandidateRole)} / {plan.CandidateType}",
            $"启动模式：{TranslateLaunchModeOverride(plan.LaunchMode)}",
            $"工作目录相对路径：{plan.WorkingDirectoryRelativePath}",
            $"缓存根目录：{plan.CacheRoot}",
            $"警告：{warnings}");
    }
}
