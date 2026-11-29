using System.Reflection;

namespace Launcher.Host;

// Native stall samples show the main menu's ~2 s frozen frame, and the ~1 GiB
// footprint spike that kills the game on the return from a run, inside
// ParticlesStorage::_particles_process. Godot simulates a GPU particle system's
// whole preprocess time in one frame, one fixed step at a time. On the iPad's
// Metal driver every step allocates command buffer resources that are released
// only when the frame completes. Cap the preprocess to a few steps; effects then
// start sparse and fill in over their lifetime instead of appearing pre-warmed.
internal static class GameParticles
{
    internal const int MaxPreprocessSteps = 10;
    const int LoggedNodes = 40;

    static readonly List<(Type Type, PropertyInfo Preprocess, PropertyInfo? FixedFps)> kinds = [];
    static PropertyInfo? nodeName;
    static object? tree;
    static EventInfo? nodeAdded;
    static Delegate? handler;
    static int capped, logged;

    internal static double CappedPreprocess(double preprocess, int fixedFps)
    {
        double step = fixedFps > 0 ? 1.0 / fixedFps : 1.0 / 30.0;
        double limit = MaxPreprocessSteps * step;
        return preprocess > limit ? limit : preprocess;
    }

    internal static void Install(object node, Assembly godot)
    {
        if (handler is not null) return;
        foreach (var name in new[] { "Godot.GpuParticles2D", "Godot.GpuParticles3D" })
        {
            var type = godot.GetType(name);
            var preprocess = type?.GetProperty("Preprocess");
            if (type is null || preprocess is not { CanRead: true, CanWrite: true } || preprocess.PropertyType != typeof(double))
                continue;
            var fixedFps = type.GetProperty("FixedFps");
            kinds.Add((type, preprocess, fixedFps?.PropertyType == typeof(int) ? fixedFps : null));
        }
        if (kinds.Count == 0)
        {
            HostDiagnostics.Stage("GPU particle preprocess cap unavailable for this Godot version");
            return;
        }

        var nodeType = godot.GetType("Godot.Node", throwOnError: true)!;
        nodeName = nodeType.GetProperty("Name");
        tree = nodeType.GetMethod("GetTree", Type.EmptyTypes)!.Invoke(node, null);
        nodeAdded = godot.GetType("Godot.SceneTree", throwOnError: true)!.GetEvent("NodeAdded");
        if (tree is null || nodeAdded?.EventHandlerType is not { } handlerType) return;
        var callback = typeof(GameParticles).GetMethod(nameof(NodeAdded), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(nodeType);
        handler = Delegate.CreateDelegate(handlerType, callback);
        nodeAdded.AddEventHandler(tree, handler);

        // Nodes that entered the tree before the hook was installed.
        var getChildren = nodeType.GetMethod("GetChildren", [typeof(bool)])!;
        var root = godot.GetType("Godot.SceneTree")!.GetProperty("Root")!.GetValue(tree);
        var pending = new Stack<object>();
        if (root is not null) pending.Push(root);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            Cap(current);
            if (getChildren.Invoke(current, [true]) is System.Collections.IEnumerable children)
                foreach (var child in children)
                    if (child is not null) pending.Push(child);
        }
        HostDiagnostics.Stage($"GPU particle preprocess capped at {MaxPreprocessSteps} steps ({capped} existing systems changed)");
    }

    internal static void End()
    {
        try { if (tree is not null && handler is not null) nodeAdded?.RemoveEventHandler(tree, handler); }
        catch (Exception error) { HostDiagnostics.Error("remove GPU particle preprocess cap", error); }
        tree = null;
        handler = null;
        if (capped > 0) HostDiagnostics.Stage($"GPU particle preprocess cap changed {capped} systems this session");
    }

    static void NodeAdded<TNode>(TNode node)
    {
        if (node is not null) Cap(node);
    }

    static void Cap(object node)
    {
        foreach (var (type, preprocessProperty, fixedFpsProperty) in kinds)
        {
            if (!type.IsInstanceOfType(node)) continue;
            try
            {
                var preprocess = (double)preprocessProperty.GetValue(node)!;
                if (preprocess <= 0) return;
                int fixedFps = fixedFpsProperty?.GetValue(node) is int fps ? fps : 0;
                var limit = CappedPreprocess(preprocess, fixedFps);
                if (limit >= preprocess) return;
                preprocessProperty.SetValue(node, limit);
                capped++;
                if (logged++ < LoggedNodes)
                    HostDiagnostics.Stage($"capped {type.Name} {nodeName?.GetValue(node)} preprocess {preprocess:0.##} s → " +
                        $"{limit:0.##} s (fixed fps {fixedFps})");
            }
            catch (Exception error)
            {
                HostDiagnostics.Error("cap GPU particle preprocess", error is TargetInvocationException { InnerException: { } cause } ? cause : error);
            }
            return;
        }
    }
}
