using System.IO;
using System.Text;
using System.Text.Json;

namespace CouchCoop.Mod.Session;

internal static class CouchCoopStorage
{
    internal enum Key { CouchPlay, QrSelection, SeatMods, SessionWebTransport }

    internal const string CouchPlayPathEnvironmentVariable = "COUCHCOOP_COUCH_PLAY";
    internal const string QrSelectionPathEnvironmentVariable = "COUCHCOOP_QR_PREFS";
    internal const string SeatModsPathEnvironmentVariable = "COUCHCOOP_SEAT_MODS";
    internal const string SessionWebTransportPathEnvironmentVariable = "COUCHCOOP_APP_CONNECTION";

    internal interface IBackend
    {
        IExportSink? ExportSink => null;
        string? ReadText(Key key);
        JsonDocument? ReadJson(Key key) => ReadText(key) is { } text ? JsonDocument.Parse(text) : null;
        bool WriteText(Key key, string text);
        bool Exists(Key key);
    }

    internal interface IExportSink
    {
        bool WriteBytes(string name, byte[] data);
        void ShowFolder();
    }

    internal static FileBackend Legacy { get; } = new();
    internal static IBackend Backend { get; set; } = Legacy;

    internal static IBackend ForKey(Key key)
    {
        var backend = Backend;
        return backend != Legacy && PathOverride(Location(key).Variable) is not null ? Legacy : backend;
    }

    internal static string FileName(Key key) => Location(key).FileName;

    private static (string FileName, string Variable) Location(Key key) => key switch
    {
        Key.CouchPlay => ("couch-play.json", CouchPlayPathEnvironmentVariable),
        Key.QrSelection => ("qr-prefs.json", QrSelectionPathEnvironmentVariable),
        Key.SeatMods => ("seat-mods.json", SeatModsPathEnvironmentVariable),
        Key.SessionWebTransport => ("app-connection.json", SessionWebTransportPathEnvironmentVariable),
        _ => throw new ArgumentOutOfRangeException(nameof(key)),
    };

    private static string? PathOverride(string variable)
    {
        var configured = Environment.GetEnvironmentVariable(variable);
        return string.IsNullOrWhiteSpace(configured) ? null : configured.Trim();
    }

    internal sealed class FileBackend : IBackend
    {
        // JSON stream reads accept a UTF-8 BOM and require UTF-8.
        private static readonly UTF8Encoding ReadEncoding = new(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true);
        private readonly Func<Key, string?> _resolvePath;

        internal FileBackend(Func<string>? localApplicationData = null)
        {
            localApplicationData ??= () => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            _resolvePath = key => ResolveDefaultPath(key, localApplicationData);
        }

        private FileBackend(Func<Key, string?> resolvePath) => _resolvePath = resolvePath;

        internal static FileBackend ForPath(string? path) => new(_ => path);

        internal string? ResolvePath(Key key) => _resolvePath(key);

        public bool Exists(Key key)
        {
            var path = ResolvePath(key);
            return !string.IsNullOrWhiteSpace(path) && File.Exists(path);
        }

        public string? ReadText(Key key)
        {
            using var stream = OpenRead(key);
            if (stream is null) return null;
            using var reader = new StreamReader(stream, ReadEncoding, detectEncodingFromByteOrderMarks: false);
            return reader.ReadToEnd();
        }

        // The stream parser preserves the handling of BOMs and malformed bytes in legacy files.
        public JsonDocument? ReadJson(Key key)
        {
            using var stream = OpenRead(key);
            return stream is null ? null : JsonDocument.Parse(stream);
        }

        private FileStream? OpenRead(Key key)
        {
            var path = ResolvePath(key);
            return string.IsNullOrWhiteSpace(path) ? null : File.OpenRead(path);
        }

        public bool WriteText(Key key, string text)
        {
            var path = ResolvePath(key);
            if (string.IsNullOrWhiteSpace(path)) return false;
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            using var stream = File.Create(path);
            stream.Write(Encoding.UTF8.GetBytes(text));
            return true;
        }

        private static string? ResolveDefaultPath(Key key, Func<string> localApplicationData)
        {
            var (fileName, variable) = Location(key);
            if (PathOverride(variable) is { } configured) return configured;
            try
            {
                var local = localApplicationData();
                return Path.Combine(string.IsNullOrWhiteSpace(local) ? Path.GetTempPath() : local,
                    "SlayTheSpire2", "couch-coop", fileName);
            }
            catch (Exception exception) when (exception is ArgumentException or PlatformNotSupportedException)
            {
                return null;
            }
        }
    }
}
