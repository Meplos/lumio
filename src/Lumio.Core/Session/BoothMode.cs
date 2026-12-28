namespace Lumio.Core.Session;

/// <summary>
/// Active capture mode chosen by the guest on the start screen.
/// </summary>
public enum BoothMode
{
    /// <summary>Single high-resolution photo.</summary>
    SinglePhoto,

    /// <summary>Double strip (two identical 5x15 cm strips with four photos) for the Canon Selphy.</summary>
    CollageStrip,

    /// <summary>4 sequential poses compiled into an animated GIF loop.</summary>
    Gif,

    /// <summary>Rapid burst sequence played forward and backward (ping-pong bounce).</summary>
    Boomerang,

    /// <summary>Short video greeting / guestbook message recorded from live view.</summary>
    VideoMessage,
}
