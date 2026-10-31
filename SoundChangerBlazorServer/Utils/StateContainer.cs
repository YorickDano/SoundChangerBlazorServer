using System.Collections.Concurrent;

namespace SoundChangerBlazorServer.Utils
{
    public class StateContainer
    {
        public readonly ConcurrentDictionary<int, object> ObjectTunnel = new();
    }
}
