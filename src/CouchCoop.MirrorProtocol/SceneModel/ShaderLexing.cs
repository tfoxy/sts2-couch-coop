namespace CouchCoop.MirrorProtocol.SceneModel;

internal static class ShaderLexing
{
    /// <summary>A character that continues a shader identifier.</summary>
    internal static bool IsIdentChar(char c) => c == '_' || char.IsLetterOrDigit(c);
}
