namespace EventStudio.App.Services;

/// <summary>
/// NFR-05: the Studio window must never compete with video encoding. On PCs without graphics acceleration (WPF draws on
/// the CPU) or viewed over Remote Desktop (every frame is also sent over the network), the window does less: preview at
/// 5 fps, animations at 10 fps; and while minimized, no preview at all. The stream and recording are unaffected (D-047).
/// </summary>
public static class UiPerformance
{
    /// <summary>Software rendering or a Remote Desktop session.</summary>
    public static bool LowPower { get; set; }

    /// <summary>False while the main window is minimized: preview frames are not even decoded.</summary>
    public static volatile bool WindowVisible = true;
}
