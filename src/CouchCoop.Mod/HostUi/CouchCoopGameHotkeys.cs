using System.Reflection;
using CouchCoop.Mod.Session;
using Godot;

namespace CouchCoop.Mod.HostUi;

/// <summary>Optional hotkey bindings across the supported game API shapes.</summary>
internal sealed class CouchCoopGameHotkeys
{
    internal static readonly CouchCoopGameHotkeys Shared = new(
        () => Type.GetType("MegaCrit.Sts2.Core.Nodes.CommonUi.NHotkeyManager, sts2"),
        // Routed through the feature record so a missing shape also shows in the compat-summary line.
        reason => CouchCoopMod.DisableFeature("game-hotkeys", reason));

    // Owner: (string, Node, Action, long). Sequenced: (string, Action, long). Plain: (string, Action), the
    // stable game's shape, with no owner and no ordering argument.
    private enum Shape { Owner, Sequenced, Plain }

    private sealed record Bindings(PropertyInfo Instance, MethodInfo Push, MethodInfo Remove, Shape Shape, long DefaultSequence);

    private readonly Lazy<Bindings?> _bindings;
    private readonly Action<string> _disable;
    private int _reported;

    /// <param name="disable">Receives the reason, once, when hotkeys turn out to be unavailable.</param>
    internal CouchCoopGameHotkeys(Func<Type?> managerType, Action<string> disable)
    {
        _disable = disable;
        _bindings = new Lazy<Bindings?>(() => Resolve(managerType));
    }

    // Resolves metadata only; the compatibility gate must not read a Godot singleton.
    internal bool IsAvailable => _bindings.Value is not null;

    internal bool TryPush(string action, Node owner, Action callback, long? sequence = null)
        => Invoke(push: true, action, owner, callback, sequence);

    internal bool TryRemove(string action, Node owner, Action callback)
        => Invoke(push: false, action, owner, callback, 0);

    private Bindings? Resolve(Func<Type?> managerType)
    {
        try
        {
            var type = managerType();
            var instance = type?.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy);
            if (type is not null && instance?.GetMethod is { IsStatic: true }
                && type.IsAssignableFrom(instance.PropertyType))
            {
                foreach (var shape in new[] { Shape.Owner, Shape.Sequenced, Shape.Plain })
                {
                    Type[] pushArgs = shape switch
                    {
                        Shape.Owner => [typeof(string), typeof(Node), typeof(Action), typeof(long)],
                        Shape.Sequenced => [typeof(string), typeof(Action), typeof(long)],
                        _ => [typeof(string), typeof(Action)],
                    };
                    Type[] removeArgs = shape == Shape.Owner
                        ? [typeof(string), typeof(Node), typeof(Action)]
                        : [typeof(string), typeof(Action)];
                    var push = type.GetMethod("PushHotkeyPressedBinding", pushArgs);
                    var remove = type.GetMethod("RemoveHotkeyPressedBinding", removeArgs);
                    if (push is { IsStatic: false, ContainsGenericParameters: false } && push.ReturnType == typeof(void)
                        && remove is { IsStatic: false, ContainsGenericParameters: false }
                        && (remove.ReturnType == typeof(void) || remove.ReturnType == typeof(long)))
                        return new Bindings(instance, push, remove, shape,
                            shape != Shape.Plain && push.GetParameters()[^1].DefaultValue is long sequence ? sequence : 0);
                }
            }

            Report("no supported binding shape");
        }
        catch (Exception exception)
        {
            Report(exception);
        }
        return null;
    }

    private bool Invoke(bool push, string action, Node owner, Action callback, long? sequence)
    {
        try
        {
            if (_bindings.Value is not { } bindings || bindings.Instance.GetValue(null) is not { } manager)
                return false;

            // The plain shape has no ordering argument, so a requested sequence is dropped there.
            object?[] args = (push, bindings.Shape) switch
            {
                (true, Shape.Owner) => [action, owner, callback, sequence ?? bindings.DefaultSequence],
                (true, Shape.Sequenced) => [action, callback, sequence ?? bindings.DefaultSequence],
                (false, Shape.Owner) => [action, owner, callback],
                _ => [action, callback],
            };
            (push ? bindings.Push : bindings.Remove).Invoke(manager, args);
            return true;
        }
        catch (Exception exception)
        {
            Report(exception);
            return false;
        }
    }

    private void Report(Exception exception)
    {
        if (exception is TargetInvocationException { InnerException: { } inner }) exception = inner;
        Report($"{exception.GetType().Name}: {exception.Message}");
    }

    private void Report(string reason)
    {
        if (Interlocked.Exchange(ref _reported, 1) == 0)
            _disable(reason);
    }
}
