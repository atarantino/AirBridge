using System.Text.Json;
using AirBridge.Core;
using AirBridge.App;

namespace AirBridge.Tests;

public sealed class SilenceStandbyTests
{
    [Fact]
    public void PeakBelowTenIsSilentAndBoundaryTenIsActive()
    {
        var below = new byte[4];
        BitConverter.TryWriteBytes(below.AsSpan(0, 2), (short)9);
        var boundary = new byte[4];
        BitConverter.TryWriteBytes(boundary.AsSpan(0, 2), (short)-10);
        Assert.False(PcmSignalDetector.ContainsSignal(below));
        Assert.True(PcmSignalDetector.ContainsSignal(boundary));
    }

    [Fact]
    public void SignalDetectorMatchesAllLaneOffsetsMinValueAndOddByteTail()
    {
        // Exercise every SIMD lane, scalar tail, short.MinValue, and trailing odd byte.
        var quiet = new short[40];
        for (var i = 0; i < quiet.Length; i++) quiet[i] = (short)((i % 19) - 9); // [-9, +9]
        var quietBytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(quiet.AsSpan()).ToArray();
        Assert.False(PcmSignalDetector.ContainsSignal(quietBytes));

        // Trailing odd byte should be ignored without crashing.
        var oddBytes = new byte[quietBytes.Length + 1];
        quietBytes.CopyTo(oddBytes, 0);
        oddBytes[^1] = 0xFF;
        Assert.False(PcmSignalDetector.ContainsSignal(oddBytes));

        foreach (var activeValue in new short[] { 10, -10, short.MaxValue, short.MinValue })
        {
            for (var position = 0; position < quiet.Length; position++)
            {
                var buffer = (short[])quiet.Clone();
                buffer[position] = activeValue;
                Assert.True(PcmSignalDetector.ContainsSignal(
                    System.Runtime.InteropServices.MemoryMarshal.AsBytes(buffer.AsSpan())));
            }
        }
    }

    [Fact]
    public void SustainedSilenceTriggersOnceAtConfiguredBoundary()
    {
        var tracker = new SilenceStandbyTracker();
        tracker.Configure(true, 10);
        for (var tick = 0; tick < 499; tick++)
            Assert.Equal(SilenceStandbyAction.None, tracker.Observe(false, true, false));
        Assert.Equal(SilenceStandbyAction.EnterStandby, tracker.Observe(false, true, false));
        Assert.Equal(SilenceStandbyAction.None, tracker.Observe(false, true, false));
    }

    [Fact]
    public void RealAudioResetsTimerAndResumesStandbyAtLiveEdge()
    {
        var tracker = new SilenceStandbyTracker();
        tracker.Configure(true, 10);
        for (var tick = 0; tick < 300; tick++) tracker.Observe(false, true, false);
        tracker.Observe(true, true, false);
        for (var tick = 0; tick < 499; tick++) Assert.Equal(SilenceStandbyAction.None, tracker.Observe(false, true, false));
        Assert.Equal(SilenceStandbyAction.EnterStandby, tracker.Observe(false, true, false));
        Assert.Equal(SilenceStandbyAction.Resume, tracker.Observe(true, true, true));
    }

    [Fact]
    public void MeasurementSuppressionPreventsAndResetsStandbyCountdown()
    {
        var tracker = new SilenceStandbyTracker();
        tracker.Configure(true, 10);
        for (var tick = 0; tick < 499; tick++) tracker.Observe(false, true, false);
        Assert.Equal(SilenceStandbyAction.None, tracker.Observe(false, true, false, suppressed: true));
        for (var tick = 0; tick < 499; tick++) Assert.Equal(SilenceStandbyAction.None, tracker.Observe(false, true, false));
    }

    [Theory]
    [InlineData(9)]
    [InlineData(601)]
    public void RejectsInvalidTimeout(int seconds)
    {
        var tracker = new SilenceStandbyTracker();
        Assert.Throws<ArgumentOutOfRangeException>(() => tracker.Configure(true, seconds));
    }

    [Fact]
    public void ResumePlanCarriesLastVolumeAndAlignmentTrim()
    {
        var receiver = new ReceiverInfo("speakerA", "Speaker A", "local", false, DateTimeOffset.UtcNow);
        var plan = ReceiverResumePlan.Create([new(receiver, StreamState.Standby, 18, DateTimeOffset.UtcNow, null, 60)]);

        var setting = Assert.Single(plan);
        Assert.Equal("speakerA", setting.ReceiverId);
        Assert.Equal(18, setting.Volume);
        Assert.Equal(60, setting.AlignmentTrimMilliseconds);
    }

    [Fact]
    public async Task ControllerWaitsForRaopStopAndDoesNotReleaseReceiverOnFailure()
    {
        var raop = new FakeRaopClient();
        var capture = new FakeCaptureService();
        await using var controller = new AirBridgeController(raop, capture);
        var receiver = new ReceiverInfo("speakerA", "Speaker A", "local", false, DateTimeOffset.UtcNow);
        controller.ConfigureSettings(new AirBridgeSettings
        {
            SilenceStandbyEnabled = true,
            SilenceStandbySeconds = 10
        });
        await controller.StartSystemAsync(receiver);
        var captureStopsBeforeStandby = capture.StopCount;
        var stopStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopCompletion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var routeFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        raop.StopAllHandler = _ =>
        {
            stopStarted.TrySetResult();
            return stopCompletion.Task;
        };
        controller.Coordinator.RouteChanged += (_, route) =>
        {
            if (route.State == StreamState.Failed) routeFailed.TrySetResult();
        };

        try
        {
            for (var tick = 0; tick < 500; tick++) controller.ObserveCaptureActivityForTest(false);
            await stopStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(StreamState.Streaming, controller.Coordinator.Route.State);
            Assert.Equal(StreamState.Streaming, Assert.Single(controller.ReceiverPlayback).State);

            stopCompletion.SetException(new IOException("receiver did not release"));
            await routeFailed.Task.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal(StreamState.Streaming, Assert.Single(controller.ReceiverPlayback).State);
            Assert.Equal(captureStopsBeforeStandby, capture.StopCount);
            Assert.Single(raop.Starts);
        }
        finally
        {
            stopCompletion.TrySetException(new IOException("receiver did not release"));
            raop.StopAllHandler = null;
        }
    }

    [Fact]
    public async Task ControllerReleasesThenFirstActiveBlockRestartsSameVolumeAndTrimWithoutRestartingCapture()
    {
        var raop = new FakeRaopClient();
        var capture = new FakeCaptureService();
        await using var controller = new AirBridgeController(raop, capture);
        var receiver = new ReceiverInfo("private-speakerA-id", "Speaker A", "local", false, DateTimeOffset.UtcNow);
        controller.ConfigureSettings(new AirBridgeSettings
        {
            ReceiverAlignmentTrimMs = new(StringComparer.Ordinal) { [receiver.Id] = 60 },
            SilenceStandbyEnabled = true,
            SilenceStandbySeconds = 10
        });
        await controller.StartSystemAsync([receiver], new Dictionary<string, int> { [receiver.Id] = 18 });
        Assert.Equal(StreamState.Streaming, controller.Coordinator.Route.State);
        var captureStopsBeforeStandby = capture.StopCount;

        for (var tick = 0; tick < 500; tick++) controller.ObserveCaptureActivityForTest(false);
        Assert.True(SpinWait.SpinUntil(
            () => controller.Coordinator.Route.State == StreamState.Standby,
            TimeSpan.FromSeconds(2)));
        Assert.Equal(captureStopsBeforeStandby, capture.StopCount);
        Assert.Equal(1, capture.StartCount);

        controller.ObserveCaptureActivityForTest(true);
        Assert.True(SpinWait.SpinUntil(
            () => controller.Coordinator.Route.State == StreamState.Streaming && raop.Starts.Count == 2,
            TimeSpan.FromSeconds(2)));

        Assert.Equal([(receiver.Id, 18), (receiver.Id, 18)], raop.Starts);
        Assert.Equal(60, controller.GetReceiverAlignmentTrim(receiver.Id));
        Assert.Equal(1, capture.StartCount);
        Assert.True(raop.StopAllCount >= 2); // initial route cleanup plus standby release
    }

    [Fact]
    public async Task VoiceCaptureDuckingSoftensThenRestoresWithoutChangingSavedVolume()
    {
        var raop = new FakeRaopClient();
        await using var controller = new AirBridgeController(raop, new FakeCaptureService());
        var receiver = new ReceiverInfo("speakerA", "Speaker A", "local", false, DateTimeOffset.UtcNow);
        await controller.StartSystemAsync([receiver], new Dictionary<string, int> { [receiver.Id] = 40 });

        await controller.SetVoiceCaptureDuckingAsync(true);
        Assert.Equal((receiver.Id, 14), Assert.Single(raop.VolumeChanges));
        Assert.Equal(40, Assert.Single(controller.ReceiverPlayback).Volume);

        await controller.SetVoiceCaptureDuckingAsync(false);
        Assert.Equal([(receiver.Id, 14), (receiver.Id, 40)], raop.VolumeChanges);
        Assert.Equal(40, Assert.Single(controller.ReceiverPlayback).Volume);
    }

    [Fact]
    public async Task VolumeChangedWhileDuckedUsesDuckedLevelAndRestoresLatestChoice()
    {
        var raop = new FakeRaopClient();
        await using var controller = new AirBridgeController(raop, new FakeCaptureService());
        var receiver = new ReceiverInfo("speakerA", "Speaker A", "local", false, DateTimeOffset.UtcNow);
        await controller.StartSystemAsync([receiver], new Dictionary<string, int> { [receiver.Id] = 40 });

        await controller.SetVoiceCaptureDuckingAsync(true);
        await controller.SetReceiverVolumeAsync(receiver.Id, 60);
        await controller.SetVoiceCaptureDuckingAsync(false);

        Assert.Equal([(receiver.Id, 14), (receiver.Id, 21), (receiver.Id, 60)], raop.VolumeChanges);
        Assert.Equal(60, Assert.Single(controller.ReceiverPlayback).Volume);
    }
}
