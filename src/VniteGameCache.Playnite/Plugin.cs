using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Playnite.SDK;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;

namespace VniteGameCache.Playnite;

public sealed class VgcPlugin : GenericPlugin
{
    private readonly string bin;
    private readonly string instance;
    private readonly ConcurrentDictionary<Guid, Action> stops = new();
    public override Guid Id { get; } = new Guid("8e020497-dde3-4603-a05e-fa095fb28274");

    public VgcPlugin(IPlayniteAPI api) : base(api)
    {
        bin = File.ReadAllText(Path.Combine(Path.GetDirectoryName(GetType().Assembly.Location), "vgc-bin.txt")).Trim();
        var data = GetPluginUserDataPath();
        Directory.CreateDirectory(data);
        var file = Path.Combine(data, "instance.txt");
        if (!File.Exists(file)) File.WriteAllText(file, Guid.NewGuid().ToString());
        instance = Guid.Parse(File.ReadAllText(file)).ToString();
    }

    private Process Start(string exe, string arguments, bool capture = false) =>
        Process.Start(new ProcessStartInfo(Path.Combine(bin, exe), arguments)
        {
            WorkingDirectory = bin, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = capture
        });

    private string Agent(Game game, string action, string options = "")
    {
        using var process = Start("VniteGameCache.Agent.exe",
            $"playnite {action} --instance {instance} --external {game.Id:D} {options}", true);
        var output = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        return process.ExitCode == 0 ? output : null;
    }

    public override IEnumerable<PlayController> GetPlayActions(GetPlayActionsArgs args)
    {
        var game = args.Game;
        var id = Agent(game, "lookup");
        if (!Guid.TryParse(id, out var internalId)) yield break;
        yield return new Controller(game, this, internalId) { Name = "VGC" };
    }

    public override IEnumerable<GameMenuItem> GetGameMenuItems(GetGameMenuItemsArgs args)
    {
        if (args.Games.Count != 1) yield break;
        var game = args.Games.Single();
        GameMenuItem Item(string title, Action action) =>
            new GameMenuItem { Description = title, MenuSection = "VGC", Action = _ => action() };
        yield return Item("Bind to VGC game", () =>
        {
            var input = PlayniteApi.Dialogs.SelectString("Internal VGC game ID", "VGC", "");
            if (input.Result && Guid.TryParse(input.SelectedString, out var id) &&
                Agent(game, "bind", $"--internal {id:D}") is null)
                PlayniteApi.Dialogs.ShowMessage("VGC binding failed.");
        });
        yield return Item("Unbind", () => Agent(game, "unbind"));
        yield return Item("Direct", () => Agent(game, "mode", "--mode Direct"));
        yield return Item("MTool", () => Agent(game, "mode", "--mode MTool"));
        yield return Item("Open VGC Control Panel", () => Start("VniteGameCache.ControlPanel.exe", ""));
        if (stops.TryGetValue(game.Id, out var stop)) yield return Item("Stop VGC session", stop);
    }

    private Process StartWrapper(Game game, string arguments)
    {
        var info = new ProcessStartInfo(Path.Combine(bin, "VniteGameCache.Wrapper.exe"), arguments)
        {
            WorkingDirectory = bin, UseShellExecute = false, CreateNoWindow = true
        };
        info.EnvironmentVariables["VGC_FRONTEND_TITLE"] = game.Name;
        if (!string.IsNullOrEmpty(game.CoverImage))
        {
            try
            {
                info.EnvironmentVariables["VGC_FRONTEND_COVER"] = PlayniteApi.Database.GetFullFilePath(game.CoverImage);
            }
            catch (Exception error)
            {
                LogManager.GetLogger().Debug(error, "Unable to resolve game cover");
            }
        }
        return Process.Start(info);
    }

    private sealed class Controller(Game game, VgcPlugin plugin, Guid id) : PlayController(game)
    {
        public override async void Play(PlayActionArgs args)
        {
            var timer = new Stopwatch();
            var ownsStop = false;
            try
            {
                using var process = plugin.StartWrapper(Game,
                    $"--frontend playnite --frontend-instance {plugin.instance} --game-id {Game.Id:D}");
                while (!process.HasExited)
                {
                    var session = await Task.Run(() => plugin.Agent(Game, "status", $"--internal {id:D} --pid {process.Id}"));
                    if (Guid.TryParse(session, out var token) && !process.HasExited)
                    {
                        ownsStop = plugin.stops.TryAdd(Game.Id, () =>
                            plugin.Agent(Game, "stop", $"--internal {id:D} --session {token:D}"));
                        timer.Start();
                        InvokeOnStarted();
                        break;
                    }
                    await Task.Delay(200);
                }

                await Task.Run(() => process.WaitForExit());
                if (!timer.IsRunning)
                    plugin.PlayniteApi.Dialogs.ShowMessage($"VGC launch ended with code {process.ExitCode}.");
            }
            catch (Exception error)
            {
                plugin.PlayniteApi.Dialogs.ShowMessage(error.Message);
            }
            finally
            {
                if (ownsStop) plugin.stops.TryRemove(Game.Id, out _);
                InvokeOnStopped(new GameStoppedEventArgs((ulong)timer.Elapsed.TotalSeconds));
            }
        }
    }
}
