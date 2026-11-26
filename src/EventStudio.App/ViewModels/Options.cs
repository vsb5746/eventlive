using EventStudio.Core.Media;

namespace EventStudio.App.ViewModels;

public sealed record DeviceOption(string Label, CaptureDevice? Device)
{
    public override string ToString() => Label;
}

public sealed record ResolutionOption(int Width, int Height, string Label)
{
    public static readonly ResolutionOption P1080 = new(1920, 1080, "1080p (1920×1080)");
    public static readonly ResolutionOption P720 = new(1280, 720, "720p (1280×720)");
    public override string ToString() => Label;
}

public sealed record SourceKindOption(SourceKind Kind, string Label)
{
    public override string ToString() => Label;
}
