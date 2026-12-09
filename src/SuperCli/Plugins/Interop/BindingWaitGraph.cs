using SuperCli.Exceptions;

namespace SuperCli.Plugins.Interop;

// One graph per host application. Only resolver calls actually blocked on another
// attempt contribute edges. A sibling with no resolver ancestry is free to join it.
internal sealed class BindingWaitGraph
{
    private readonly Dictionary<BindingToken, List<BindingToken[]>> waits = [];

    internal IDisposable Enter(BindingToken[] path)
    {
        var target = path[^1];
        lock (waits)
        {
            // Walk upstream from each waiting resolver. If the target already depends
            // on one of them, adding this wait would prevent both from completing.
            var upstream = new Stack<BindingToken>();
            var seen = new HashSet<BindingToken>();
            PushResolvers(path, upstream);
            while (upstream.TryPop(out var resolver))
            {
                if (resolver == target)
                    throw new PluginConfigurationException("Circular binding between pending service exports.");
                if (seen.Add(resolver) && waits.TryGetValue(resolver, out var dependencies))
                    foreach (var dependency in dependencies) PushResolvers(dependency, upstream);
            }
            if (!waits.TryGetValue(target, out var waiters)) waits.Add(target, waiters = []);
            waiters.Add(path);
        }
        return new Wait(this, path);
    }

    private static void PushResolvers(BindingToken[] path, Stack<BindingToken> stack)
    {
        for (int i = 0; i < path.Length - 1; i++) stack.Push(path[i]);
    }

    private sealed class Wait(BindingWaitGraph graph, BindingToken[] path) : IDisposable
    {
        public void Dispose()
        {
            lock (graph.waits)
            {
                var waiters = graph.waits[path[^1]];
                waiters.Remove(path);
                if (waiters.Count == 0) graph.waits.Remove(path[^1]);
            }
        }
    }
}
