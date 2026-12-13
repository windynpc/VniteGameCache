using System.Text.Json;
using VniteGameCache.Contracts;
using VniteGameCache.Launching;
using VniteGameCache.Persistence;

namespace VniteGameCache.Wrapper;

public static class WrapperProgram
{
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int MessageBox(IntPtr hWnd, string text, string caption, uint type);

    public static async Task<int> MainAsync(string[] args)
    {
        WrapperRunResult runResult;
        try
        {
            var options = ParseArgs(args);
            var request = await ReadRequestAsync(options);
            runResult = await WrapperRunner.RunAsync(
                request,
                options,
                CancellationToken.None,
                (req, dbPath, cancel) => new PreparationWindow(req, dbPath, cancel));
        }
        catch (Exception error)
        {
            var requestId = Guid.Empty;
            var gameId = string.Empty;
            var errorCode = error switch
            {
                LaunchArgumentException launchError => launchError.Code,
                WrapperGameResolutionException resolutionError => resolutionError.Code,
                _ => "invalid_request"
            };
            runResult = new WrapperRunResult(
                (int)WrapperExitCode.InvalidRequest,
                new LaunchResult
                {
                    RequestId = requestId,
                    GameId = gameId,
                    Success = false,
                    ExitCode = (int)WrapperExitCode.InvalidRequest,
                    Error = new ErrorResult
                    {
                        RequestId = requestId,
                        GameId = gameId,
                        Code = errorCode,
                        Message = error.Message
                    }
                });
        }

        await Console.Out.WriteLineAsync(ProtocolJson.Serialize(runResult.Result));

        if (!runResult.Result.Success && runResult.ExitCode != (int)WrapperExitCode.Cancelled && runResult.Result.Error is { } err)
        {
            var msg = err.Message;
            if (err.Code == "GameRecordNotFound" || msg.StartsWith("Game not found:", StringComparison.OrdinalIgnoreCase))
            {
                msg = $"{msg}\n\n原因：此游戏在 Vnite 中重新添加后 ID 已变更，与插件本地数据库脱节。\n请在 VGC 控制台或 Vnite 插件界面点击【重新同步/一键接管】。";
            }
            MessageBox(IntPtr.Zero, $"无法通过 Vnite 游戏缓存启动：\n\n{msg}", "Vnite 游戏缓存启动器 (VGC)", 0x10);
        }

        return runResult.ExitCode;
    }

    public static WrapperOptions ParseArgs(IReadOnlyList<string> args)
    {
        string? requestJson = null;
        string? requestFile = null;
        string? gameId = null;
        string? databasePath = null;
        string? agentPath = null;
        string? logDirectory = null;
        string? dotnetPath = null;
        string? vniteId = null;
        string? sourceRoot = null;
        string? shortcutPath = null, frontend = null;
        var instance = "default";

        for (var index = 0; index < args.Count; index++)
        {
            var arg = args[index];
            string NextValue()
            {
                if (index + 1 >= args.Count)
                {
                    throw new ArgumentException($"Missing value for {arg}");
                }

                index++;
                return NormalizeArgumentValue(args[index]);
            }

            void AssignGameId(string value)
            {
                if (!string.IsNullOrWhiteSpace(gameId))
                {
                    throw new LaunchArgumentException("DuplicateGameIdArgument", "Duplicate --game-id argument.");
                }

                gameId = LaunchArgumentCodec.NormalizeGameId(value);
            }

            if (arg.StartsWith("--game-id=", StringComparison.OrdinalIgnoreCase))
            {
                AssignGameId(arg["--game-id=".Length..]);
                continue;
            }

            switch (arg)
            {
                case "--request-json":
                    requestJson = NextValue();
                    break;
                case "--request-file":
                    requestFile = NextValue();
                    break;
                case "--game-id":
                    AssignGameId(NextValue());
                    break;
                case "--frontend":
                    frontend = NextValue();
                    ArgumentException.ThrowIfNullOrWhiteSpace(frontend);
                    break;
                case "--frontend-instance":
                    instance = NextValue();
                    break;
                case "--vnite-id":
                    vniteId = NextValue();
                    break;
                case "--source-root":
                    sourceRoot = NextValue();
                    break;
                case "--shortcut-path":
                    shortcutPath = NextValue();
                    break;
                case "--db-path":
                    databasePath = NextValue();
                    break;
                case "--agent-path":
                    agentPath = NextValue();
                    break;
                case "--log-dir":
                    logDirectory = NextValue();
                    break;
                case "--dotnet-path":
                    dotnetPath = NextValue();
                    break;
                default:
                    throw new ArgumentException($"Unknown argument: {arg}");
            }
        }

        return new WrapperOptions(requestJson, requestFile, gameId, databasePath, agentPath, logDirectory, dotnetPath, vniteId, sourceRoot, shortcutPath, frontend, instance);
    }

    private static string NormalizeArgumentValue(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length >= 2 &&
            ((trimmed[0] == '\'' && trimmed[^1] == '\'') ||
             (trimmed[0] == '"' && trimmed[^1] == '"')))
        {
            return trimmed[1..^1];
        }

        return trimmed;
    }

    public static async Task<LaunchRequest> ReadRequestAsync(WrapperOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.GameId))
        {
            return ReadRequestFromDatabase(options.GameId, options);
        }

        var json = options.RequestJson;
        if (string.IsNullOrWhiteSpace(json) && !string.IsNullOrWhiteSpace(options.RequestFile))
        {
            json = await File.ReadAllTextAsync(options.RequestFile);
        }

        if (string.IsNullOrWhiteSpace(json))
        {
            throw new ArgumentException("Either --game-id, --request-json, or --request-file is required");
        }

        return ProtocolJson.Deserialize<LaunchRequest>(json)
               ?? throw new ArgumentException("Launch request could not be parsed");
    }

    private static LaunchRequest ReadRequestFromDatabase(string gameId, WrapperOptions wrapperOptions)
    {
        var resolvedPath = string.IsNullOrWhiteSpace(wrapperOptions.DatabasePath)
            ? VgcSettingsStore.ResolveDatabasePath()
            : wrapperOptions.DatabasePath;
        SqliteConnectionFactory factory;
        if (File.Exists(resolvedPath))
        {
            factory = new SqliteConnectionFactory(new DatabaseOptions(resolvedPath, BusyTimeoutMilliseconds: 1500, ReadOnly: true));
        }
        else
        {
            factory = new SqliteConnectionFactory(new DatabaseOptions(resolvedPath, BusyTimeoutMilliseconds: 1500));
            new MigrationRunner(factory).Initialize();
        }
        var repository = new GameRepository(factory);
        var game = WrapperGameResolver.Resolve(
            repository,
            gameId,
            new WrapperGameResolutionHints(wrapperOptions.VniteId, wrapperOptions.SourceRoot,
                wrapperOptions.Frontend, wrapperOptions.FrontendInstance));

        return new LaunchRequest
        {
            RequestId = Guid.NewGuid(),
            GameId = game.GameId,
            ExecutablePath = game.ExecutablePath,
            WorkingDirectory = game.WorkingDirectory,
            Arguments = ParseArguments(game.ArgumentsJson),
            RequireSourceExecutable = false
        };
    }

    private static IReadOnlyList<string> ParseArguments(string argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return Array.Empty<string>();
        }

        try
        {
            return JsonSerializer.Deserialize<IReadOnlyList<string>>(argumentsJson) ?? Array.Empty<string>();
        }
        catch (JsonException error)
        {
            throw new ArgumentException($"Game arguments_json could not be parsed: {error.Message}", error);
        }
    }
}
