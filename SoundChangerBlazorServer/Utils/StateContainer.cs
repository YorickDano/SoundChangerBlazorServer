using System.Collections.Concurrent;

namespace SoundChangerBlazorServer.Utils
{
    public class StateContainer
    {
        public readonly ConcurrentDictionary<int, object> ObjectTunnel = new();
        public readonly ConcurrentDictionary<string, object> ObjectContainer = new();
        public string GeniusToken { get; set; }
    }
}
