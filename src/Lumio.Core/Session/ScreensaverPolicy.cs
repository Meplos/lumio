namespace Lumio.Core.Session;

/// <summary>Idle rules for the guest screensaver.</summary>
public static class ScreensaverPolicy
{
    public const int IdleTimeoutSeconds = 90;

    /// <summary>
    /// The screensaver only appears after the idle timeout and never while a capture, review, gallery,
    /// print or admin session is running.
    /// </summary>
    public static bool ShouldShow(TimeSpan idleTime, bool operationInProgress) =>
        !operationInProgress && idleTime >= TimeSpan.FromSeconds(IdleTimeoutSeconds);
}
