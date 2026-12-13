using System.Collections.Concurrent;
using System.Diagnostics;
using VniteGameCache.Contracts;
using VniteGameCache.Persistence;

namespace VniteGameCache.ControlPanel;

internal sealed partial class MainForm
{
    private void LoadStatus() => LoadStatus(probeSources: false);

    private void LoadStatus(bool probeSources)
    {
        var loadWatch = Stopwatch.StartNew();
        try
        {
            _sourcesProbed = probeSources;
            var settingsHealth = VgcSettingsStore.LoadWithDiagnostics();
            SetSettingsStatus(settingsHealth);
            var databaseOptions = new DatabaseOptions(VgcSettingsStore.ResolveDatabasePath());
            var factory = new SqliteConnectionFactory(databaseOptions);
            var migrations = new MigrationRunner(factory);
            migrations.Initialize();

            var databaseReadStarted = loadWatch.ElapsedMilliseconds;
            var games = new GameRepository(factory).List();
            var archives = new ArchiveSourceRepository(factory).List()
                .ToDictionary(source => source.GameId, StringComparer.OrdinalIgnoreCase);
            var databaseReadMs = loadWatch.ElapsedMilliseconds - databaseReadStarted;
            var installedVersion = ReadInstalledPluginVersion();
            var latestActivity = ReadLatestActivity();
            var copyProgress = ReadLatestCopyProgress();
            var diagnostics = ReadAdoptDiagnostics();
            var residueDiagnostics = ReadTakeoverResidueDiagnostics();
            var launchEvidence = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var launchStates = ReadLaunchStates(launchEvidence);
            var totalCacheBytes = games.Sum(game => game.CacheSizeBytes);
            var readyCount = games.Count(game => game.CacheStatus == CacheStatus.Ready);
            var runningCount = games.Count(game => game.CacheStatus == CacheStatus.Running);
            var failedCount = games.Count(game => game.CacheStatus == CacheStatus.Failed);
            var rowBuildStarted = loadWatch.ElapsedMilliseconds;
            var prober = probeSources ? new SourceAvailabilityProber() : null;
            var rows = BuildRowsCore(games, archives, diagnostics, residueDiagnostics, launchStates, launchEvidence, probeSources, prober);
            var rowBuildMs = loadWatch.ElapsedMilliseconds - rowBuildStarted;
            rows = rows.Select(row =>
            {
                var hasLocalCache = !string.IsNullOrWhiteSpace(row.CacheRoot) && Directory.Exists(row.CacheRoot);
                var translationStatus = ArchiveAwaitingExtraction(row)
                    ? "压缩包未解压：能力待检测"
                    : string.IsNullOrWhiteSpace(row.GameId) || (string.IsNullOrWhiteSpace(row.CacheRoot) && string.IsNullOrWhiteSpace(row.SourceRoot))
                        ? "无可扫描目录"
                        : !probeSources && !hasLocalCache
                            ? "未缓存（按需探源）"
                            : "扫描中";
                return row with { TranslationStatus = translationStatus };
            }).ToList();
            _pluginStatus.Text = DescribePluginInstallation(_projectRoot, installedVersion);
            _databaseStatus.Text = $"{databaseOptions.DatabasePath}；游戏 {games.Count} 个；Schema {Schema.CurrentVersion}";
            _cacheStatus.Text = $"Ready {readyCount}，Running {runningCount}，Failed {failedCount}，缓存占用 {ToMb(totalCacheBytes):N0} MB";
            _recentStatus.Text = latestActivity;
            _adoptStatus.Text = diagnostics is null
                ? "暂无接管诊断；点击“一键修复接管”或重启 Vnite 后生成"
                : $"{TranslateAdoptStatus(diagnostics.Status)}；候选 {diagnostics.CandidateCount}，已接管 {diagnostics.AdoptedCount}，剩余 {diagnostics.RemainingCount}，跳过 {diagnostics.Skipped.Count}，根目录 {diagnostics.Roots.Count} 个，更新时间 {diagnostics.TimestampUtc}";
            _copyProgressStatus.Text = copyProgress;
            _databaseCard.Text = $"数据库\n{games.Count:N0} 个游戏";
            _cachedCard.Text = $"已缓存\n{readyCount:N0} 个 / {ToMb(totalCacheBytes):N0} MB";
            _pendingCard.Text = $"待处理\n{rows.Count(row => row.ManagedStatus != "已接管" || !string.IsNullOrWhiteSpace(row.Issue)):N0} 个";
            _taskCard.Text = $"后台任务\n{runningCount:N0} 个运行";
            _failedCard.Text = $"启动失败\n{rows.Count(row => row.LaunchExitStatus == SessionExitStatus.LaunchFailed || row.CacheStatus == "失败"):N0} 个";
            _skippedCard.Text = $"跳过/残留\n{(diagnostics?.Skipped.Count ?? 0) + (residueDiagnostics?.Residues.Count ?? 0):N0} 个";
            _translationScanTimes.Clear();
            _manualTranslationScans.Clear();
            _allRows = rows;
            ApplyGameFilters();
            RefreshPlayerRows();
            var modeText = probeSources && prober is not null
                ? $"已探源（可达根 {prober.GetRootSummary().ReachableRoots} / 不可达根 {prober.GetRootSummary().UnreachableRoots}）"
                : "本地优先（未唤醒 NAS）";
            _databaseStatus.Text += $"；初始加载 {loadWatch.ElapsedMilliseconds} ms（数据库 {databaseReadMs}，游戏列表 {rowBuildMs}，{modeText}）";
            _databaseStatus.Text += "；翻译扫描中";
            StartTranslationStatusScan(rows, probeSources);
        }
        catch (Exception error)
        {
            _pluginStatus.Text = "读取失败";
            if (string.IsNullOrWhiteSpace(_settingsStatus.Text) || _settingsStatus.Text == "读取中...")
            {
                _settingsStatus.Text = "读取失败";
                _settingsStatus.ForeColor = ThemeColors.ErrorText;
            }
            _databaseStatus.Text = error.Message;
            _cacheStatus.Text = "未知";
            _recentStatus.Text = "请先确认插件已安装，并至少启动过一次 Vnite";
            _adoptStatus.Text = "未知";
            _copyProgressStatus.Text = "未知";
            _translationScanTimes.Clear();
            _manualTranslationScans.Clear();
            _allRows = [];
            _gamesGrid.DataSource = Array.Empty<GameRow>();
            RefreshPlayerRows();
            UpdateDetailsPanel();
        }
    }

    private async Task RefreshSourcesOnDemandAsync()
    {
        _databaseStatus.Text = "正在按需探测源目录与 NAS 共享可达性…";
        UseWaitCursor = true;
        try
        {
            await Task.Run(() =>
            {
                // Run the probe pass on a background thread so UI stays responsive.
                var factory = new SqliteConnectionFactory(new DatabaseOptions(VgcSettingsStore.ResolveDatabasePath()));
                new MigrationRunner(factory).Initialize();
                var games = new GameRepository(factory).List();
                var archives = new ArchiveSourceRepository(factory).List()
                    .ToDictionary(source => source.GameId, StringComparer.OrdinalIgnoreCase);
                var prober = new SourceAvailabilityProber();
                foreach (var game in games)
                {
                    if (archives.TryGetValue(game.GameId, out var archive))
                    {
                        prober.ProbeArchiveSource(archive.ArchivePath);
                    }
                    else
                    {
                        prober.ProbeDirectorySource(game.SourceRoot, game.ExecutablePath);
                    }
                }
            });
            if (!IsDisposed)
            {
                LoadStatus(probeSources: true);
            }
        }
        catch (Exception error)
        {
            if (!IsDisposed)
            {
                MessageBox.Show(this, $"刷新源状态失败：{error.Message}", "刷新源状态", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        finally
        {
            if (!IsDisposed) UseWaitCursor = false;
        }
    }

    private void RefreshSelectedGameSourceStatus()
    {
        if (GetSelectedRow() is not { } row || string.IsNullOrWhiteSpace(row.GameId)) return;
        _ = Task.Run(() =>
        {
            var prober = new SourceAvailabilityProber();
            var probe = string.IsNullOrWhiteSpace(row.ArchivePath)
                ? prober.ProbeDirectorySource(row.SourceRoot, row.ExecutablePath)
                : prober.ProbeArchiveSource(row.ArchivePath);
            var issue = !probe.RootReachable && !string.IsNullOrWhiteSpace(probe.RootKey)
                ? $"游戏源根目录不可达（{probe.RootKey}）"
                : !probe.SourceExists
                    ? (string.IsNullOrWhiteSpace(row.ArchivePath) ? "游戏本体目录不存在或不可访问" : "游戏压缩包不存在或不可访问")
                    : !probe.ExecutableExists
                        ? "真实启动程序不存在或不可访问"
                        : "";
            var translation = ArchiveAwaitingExtraction(row)
                ? "压缩包未解压：能力待检测"
                : probe.SourceExists || (!string.IsNullOrWhiteSpace(row.CacheRoot) && Directory.Exists(row.CacheRoot))
                    ? $"MTool：{DescribeMToolCapability(row.CacheRoot, probe.SourceExists ? ContentSourceRoot(row) : "")}；翻译：{DescribeTranslationCapability(probe.SourceExists ? ContentSourceRoot(row) : "", row.CacheRoot, row.ExecutablePath)}"
                    : "源目录不可访问";
            if (IsDisposed || !IsHandleCreated) return;
            BeginInvoke(() =>
            {
                if (IsDisposed) return;
                _allRows = _allRows.Select(item => item.GameId == row.GameId
                    ? item with { Issue = issue, TranslationStatus = translation }
                    : item).ToList();
                _translationScanTimes[row.GameId] = DateTimeOffset.UtcNow;
                ApplyGameFilters();
            });
        });
    }

    private void StartTranslationStatusScan(IReadOnlyList<GameRow> rows, bool includeSourceRoot)
    {
        var version = Interlocked.Increment(ref _translationScanVersion);
        var scanStartedUtc = DateTimeOffset.UtcNow;
        var scanWatch = Stopwatch.StartNew();
        _ = Task.Run(() =>
        {
            var capabilities = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Exception? scanError = null;
            try
            {
                Parallel.ForEach(rows, new ParallelOptions { MaxDegreeOfParallelism = 4 }, row =>
                {
                    if (version != Volatile.Read(ref _translationScanVersion)) return;
                    if (ArchiveAwaitingExtraction(row) || string.IsNullOrWhiteSpace(row.GameId) ||
                        (string.IsNullOrWhiteSpace(row.CacheRoot) && string.IsNullOrWhiteSpace(row.SourceRoot))) return;
                    var hasLocalCache = !string.IsNullOrWhiteSpace(row.CacheRoot) && Directory.Exists(row.CacheRoot);
                    if (!includeSourceRoot && !hasLocalCache) return;
                    var scannedSourceRoot = includeSourceRoot ? ContentSourceRoot(row) : "";
                    capabilities[row.GameId] = $"MTool：{DescribeMToolCapability(row.CacheRoot, scannedSourceRoot)}；翻译：{DescribeTranslationCapabilityCore(ContentSourceRoot(row), row.CacheRoot, row.ExecutablePath, allowSourceAccess: includeSourceRoot)}";
                });
            }
            catch (Exception error)
            {
                scanError = error;
            }

            if (version != Volatile.Read(ref _translationScanVersion) || IsDisposed || !IsHandleCreated) return;
            BeginInvoke(() =>
            {
                if (version != _translationScanVersion || IsDisposed) return;
                var scannedUtc = DateTimeOffset.UtcNow;
                _allRows = _allRows.Select(row =>
                {
                    if (_manualTranslationScans.Contains(row.GameId) ||
                        (_translationScanTimes.TryGetValue(row.GameId, out var manualUtc) && manualUtc > scanStartedUtc)) return row;
                    if (capabilities.TryGetValue(row.GameId, out var capability))
                    {
                        _translationScanTimes[row.GameId] = scannedUtc;
                        return row with { TranslationStatus = capability };
                    }
                    return row.TranslationStatus == "扫描中" ? row with { TranslationStatus = "扫描失败" } : row;
                }).ToList();
                ApplyGameFilters();
                _databaseStatus.Text = _databaseStatus.Text.Replace("翻译扫描中",
                    scanError is null ? $"翻译扫描完成 {scanWatch.ElapsedMilliseconds} ms" : "翻译扫描失败");
            });
        });
    }

    private void RefreshSelectedTranslationStatus()
    {
        if (GetSelectedRow() is not { } row || string.IsNullOrWhiteSpace(row.GameId)) return;
        if (ArchiveAwaitingExtraction(row))
        {
            MessageBox.Show(this, "压缩包尚未解压。首次缓存完成后再扫描 MTool 和翻译程序。", "可翻译状态", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (!_manualTranslationScans.Add(row.GameId)) return;
        var version = Volatile.Read(ref _translationScanVersion);
        _translationScanTimes.Remove(row.GameId);
        _allRows = _allRows.Select(item => item.GameId == row.GameId ? item with { TranslationStatus = "扫描中" } : item).ToList();
        ApplyGameFilters();
        _ = Task.Run(() =>
        {
            string status;
            try
            {
                status = $"MTool：{DescribeMToolCapability(row.CacheRoot, ContentSourceRoot(row))}；翻译：{DescribeTranslationCapability(ContentSourceRoot(row), row.CacheRoot, row.ExecutablePath)}";
            }
            catch
            {
                status = "扫描失败";
            }
            if (IsDisposed || !IsHandleCreated) return;
            BeginInvoke(() =>
            {
                if (IsDisposed || version != _translationScanVersion) return;
                _manualTranslationScans.Remove(row.GameId);
                if (status != "扫描失败") _translationScanTimes[row.GameId] = DateTimeOffset.UtcNow;
                _allRows = _allRows.Select(item => item.GameId == row.GameId ? item with { TranslationStatus = status } : item).ToList();
                ApplyGameFilters();
            });
        });
    }
}
