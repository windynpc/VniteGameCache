using System.Text.Json.Serialization;

namespace VniteGameCache.Contracts;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SessionExitStatus
{
    Unknown = 0,
    Running = 1,
    NormalExit = 2,
    UserStopped = 3,
    ExternallyStopped = 4,
    Cancelled = 5,
    LaunchFailed = 6,
    DuplicateIgnored = 7
}
