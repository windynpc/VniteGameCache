using VniteGameCache.Persistence;
using VniteGameCache.Caching;

namespace VniteGameCache.Agent;

public static partial class AgentProgram
{
    private static int PlayniteCommand(string[] args)
    {
        var factory = OpenFactory(args);
        var repository = new GameRepository(factory);
        string Key(string option) => Guid.Parse(RequireOption(args, option)).ToString("D");
        var instance = Key("--instance");
        var external = Key("--external");
        var game = repository.FindBinding("playnite", instance, external);
        switch (args[1])
        {
            case "bind":
            case "unbind":
                using (var connection = factory.OpenConnection())
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = args[1] == "bind"
                        ? """
                          INSERT INTO game_frontend_bindings (frontend, frontend_instance, external_game_id, game_id)
                          VALUES ('playnite', $instance, $external, $game)
                          ON CONFLICT(frontend, frontend_instance, external_game_id)
                          DO UPDATE SET game_id=excluded.game_id, binding_state='Managed'
                          """
                        : """
                          DELETE FROM game_frontend_bindings
                          WHERE frontend='playnite' AND frontend_instance=$instance AND external_game_id=$external
                          """;
                    command.Parameters.AddWithValue("$instance", instance);
                    command.Parameters.AddWithValue("$external", external);
                    if (args[1] == "bind") command.Parameters.AddWithValue("$game", Key("--internal"));
                    command.ExecuteNonQuery();
                }
                return 0;
            case "mode" when game is not null:
                var mode = RequireOption(args, "--mode") switch
                {
                    "Direct" => GameLaunchModeOverride.Direct,
                    "MTool" => GameLaunchModeOverride.MTool,
                    _ => throw new ArgumentException("Invalid launch mode")
                };
                using (var connection = factory.OpenConnection())
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "UPDATE games SET launch_mode_override=$mode WHERE game_id=$id";
                    command.Parameters.AddWithValue("$mode", mode.ToString());
                    command.Parameters.AddWithValue("$id", game.GameId);
                    command.ExecuteNonQuery();
                }
                return 0;
            case "lookup":
                Console.WriteLine(game?.GameId);
                return game is null ? 3 : 0;
            case "status":
            case "stop":
                var session = new GameSessions(factory).GetSessionStatus(Key("--internal"));
                if (session is null) return 3;
                if (args[1] == "status")
                {
                    if (session.WrapperPid.ToString() != RequireOption(args, "--pid")) return 3;
                    Console.WriteLine(session.SessionId);
                    return 0;
                }
                if (session.SessionId != Key("--session")) return 3;
                return args[1] == "status" || new GameSessions(factory).StopSession(session) ? 0 : 3;
            default:
                return 3;
        }
    }
}
