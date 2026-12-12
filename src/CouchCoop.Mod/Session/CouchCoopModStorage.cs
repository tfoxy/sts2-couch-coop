using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Key = CouchCoop.Mod.Session.CouchCoopStorage.Key;

namespace CouchCoop.Mod.Session;

internal sealed class CouchCoopModStorage
{
    internal static readonly CouchCoopModStorage Shared = new(
        () => Type.GetType("MegaCrit.Sts2.Core.Modding.ModStorage, sts2"),
        CouchCoopStorage.Legacy, CouchCoopLog.Warn);

    private sealed record Bindings(MethodInfo For, MethodInfo ReadText, MethodInfo WriteText, MethodInfo Exists,
        ExportBindings? Export);
    private sealed record ExportBindings(MethodInfo WriteBytes, MethodInfo ShowFolder);

    private readonly Lazy<Bindings?> _bindings;
    private readonly Lazy<CouchCoopStorage.IBackend> _backend;

    internal CouchCoopModStorage(Func<Type?> storageType, CouchCoopStorage.FileBackend legacy, Action<string> warn)
    {
        _bindings = new(() => Resolve(storageType()));
        _backend = new(() =>
        {
            var bindings = _bindings.Value ?? throw new TypeLoadException("ModStorage is unavailable on this build");
            try
            {
                var storage = Invoke(bindings.For, null, ["couchcoop"])
                    ?? throw new InvalidOperationException("ModStorage returned no storage for couchcoop");
                return new Backend(bindings, storage, legacy, warn);
            }
            catch (TargetInvocationException exception) when (exception.InnerException is { } inner)
            {
                throw new InvalidOperationException(inner.Message, inner);
            }
        });
    }

    // Metadata only, so the compatibility gate can check signatures without opening game storage.
    internal bool IsAvailable => _bindings.Value is not null;
    internal bool HasExportBindings => _bindings.Value?.Export is not null;
    internal CouchCoopStorage.IBackend Open() => _backend.Value;

    private static Bindings? Resolve(Type? type)
    {
        if (type is null) return null;

        MethodInfo Require(string name, BindingFlags scope, Type result, Type[] parameters)
            => Find(type, name, scope, result, parameters) ?? throw new MissingMethodException(type.FullName, name);

        return new(
            Require("For", BindingFlags.Static, type, [typeof(string)]),
            Require("ReadText", BindingFlags.Instance, typeof(string), [typeof(string)]),
            Require("WriteText", BindingFlags.Instance, typeof(bool), [typeof(string), typeof(string)]),
            Require("Exists", BindingFlags.Instance, typeof(bool), [typeof(string)]),
            ResolveExport(type));
    }

    private static ExportBindings? ResolveExport(Type type)
    {
        var writeBytes = Find(type, "WriteBytes", BindingFlags.Instance, typeof(bool), [typeof(string), typeof(byte[])]);
        var showFolder = Find(type, "ShowFolder", BindingFlags.Instance, typeof(void), []);
        return writeBytes is not null && showFolder is not null ? new(writeBytes, showFolder) : null;
    }

    private static MethodInfo? Find(Type type, string name, BindingFlags scope, Type result, Type[] parameters)
    {
        var method = type.GetMethod(name, 0, BindingFlags.Public | BindingFlags.ExactBinding | scope,
            binder: null, types: parameters, modifiers: null);
        return method?.ReturnType == result ? method : null;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static object? Invoke(MethodInfo method, object? instance, object?[] arguments)
        => method.Invoke(instance, arguments);

    private sealed class ExportSink(ExportBindings bindings, object storage) : CouchCoopStorage.IExportSink
    {
        public bool WriteBytes(string name, byte[] data) => (bool)Invoke(bindings.WriteBytes, storage, [name, data])!;
        public void ShowFolder() => Invoke(bindings.ShowFolder, storage, []);
    }

    private sealed class Backend(
        Bindings bindings, object storage, CouchCoopStorage.FileBackend legacy, Action<string> warn)
        : CouchCoopStorage.IBackend
    {
        private readonly object _gate = new();
        public CouchCoopStorage.IExportSink? ExportSink { get; } = bindings.Export is { } export
            ? new ExportSink(export, storage) : null;

        public bool Exists(Key key)
        {
            var name = CouchCoopStorage.FileName(key);
            lock (_gate)
            {
                try { return (bool)Invoke(bindings.Exists, storage, [name])! || legacy.Exists(key); }
                catch (Exception) { return false; }
            }
        }

        public string? ReadText(Key key)
        {
            var name = CouchCoopStorage.FileName(key);
            lock (_gate)
            {
                try
                {
                    if ((bool)Invoke(bindings.Exists, storage, [name])!)
                        return (string?)Invoke(bindings.ReadText, storage, [name]);
                }
                catch (Exception) { return null; }

                // Keep the existence check and the copy together so a concurrent write takes precedence.
                var text = legacy.Exists(key) ? legacy.ReadText(key) : null;
                if (text is not null) TryWrite(name, text);
                return text;
            }
        }

        public bool WriteText(Key key, string text)
        {
            lock (_gate) return TryWrite(CouchCoopStorage.FileName(key), text);
        }

        public JsonDocument? ReadJson(Key key)
        {
            try { return ReadText(key) is { } text ? JsonDocument.Parse(text) : null; }
            catch (DecoderFallbackException)
            {
                // Legacy JSON can still be read when undecodable bytes are in an unused property.
                warn($"mod-storage copy skipped for {CouchCoopStorage.FileName(key)}: legacy text is not valid UTF-8");
                return legacy.ReadJson(key);
            }
        }

        private bool TryWrite(string name, string text)
        {
            string reason;
            try
            {
                if ((bool)Invoke(bindings.WriteText, storage, [name, text])!) return true;
                reason = "WriteText returned false";
            }
            catch (Exception exception)
            {
                if (exception is TargetInvocationException { InnerException: { } inner }) exception = inner;
                reason = $"{exception.GetType().Name}: {exception.Message}";
            }

            warn($"mod-storage write failed for {name}: {reason}");
            return false;
        }
    }
}
