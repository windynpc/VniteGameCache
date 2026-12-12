namespace VniteGameCache.Contracts;

public static class SessionSignal
{
    public static string Name(Guid requestId) => $@"Local\VGC.Stop.{requestId:N}";
}
