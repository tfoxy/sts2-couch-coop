namespace CouchCoop.Mod.HostUi;

/// <summary>
/// Where the native app connection row sits in the 1920×1080 design space: in the strip under the right-hand
/// companion card, as wide as that card, so it is in the same place in both dialogs and nothing moves for it.
/// Its list opens upward.
/// </summary>
internal static class AppConnectionRowLayout
{
    public const float Gap = 4f;
    public const float Width = CouchCoopSeatModLayout.Width;
    public const float Height = CouchCoopQrHostSelect.RowHeight;
    public const float Left = CouchCoopSeatModLayout.Left;
    public const float Top = CouchCoopSeatModLayout.Top + CouchCoopSeatModLayout.Height + Gap;
}
