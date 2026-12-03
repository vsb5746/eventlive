namespace EventStudio.Media.Tests;

/// <summary>
/// Tests that run FFmpeg and check it keeps up with real time (frames in N seconds, healing within 10 s). They run one
/// at a time, after the parallel tests, so other tests' CPU use can't make them fail on small CI runners.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class RealtimeCollection
{
    public const string Name = "Real-time FFmpeg";
}
