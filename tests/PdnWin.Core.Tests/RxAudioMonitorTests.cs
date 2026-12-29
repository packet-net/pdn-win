using System.Collections.Concurrent;
using System.Diagnostics;
using M0LTE.Radio.Audio;
using PdnWin.Core.Stations;

namespace PdnWin.Core.Tests;

public class RxAudioMonitorTests
{
    [Fact]
    public async Task A_failing_output_disposes_and_a_throwing_fault_handler_does_not_escape_the_writer_thread()
    {
        var output = new ThrowingOutput(48000);
        var faulted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var monitor = new RxAudioMonitor(output, 48000, _ =>
        {
            faulted.TrySetResult();
            throw new InvalidOperationException("the UI has gone");
        });
        monitor.Write(new float[960]);

        await faulted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await output.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        monitor.Dispose();
    }

    [Fact]
    public async Task Disposing_is_bounded_does_not_close_the_output_while_a_write_is_blocked_and_closes_it_after()
    {
        var output = new BlockingOutput(48000);
        var monitor = new RxAudioMonitor(output, 48000);
        monitor.Write(new float[960]);
        await output.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        var watch = Stopwatch.StartNew();
        monitor.Dispose();
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1), "disposing waits only a bounded time");
        output.Disposed.Task.IsCompleted.Should().BeFalse("the writer still owns the output until its write returns");
        monitor.Closed.IsCompleted.Should().BeFalse();

        output.Release.TrySetResult();
        await output.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await monitor.Closed.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        output.DisposedDuringWrite.Should().BeFalse("the output was closed only after the blocking write returned");
    }

    [Fact]
    public async Task Received_audio_reaches_the_output_scaled_and_muted_when_transmitting()
    {
        var output = new CollectingOutput(48000);
        using var monitor = new RxAudioMonitor(output, 48000);
        monitor.VolumeDb = -6;
        var block = new float[960];
        Array.Fill(block, 1f);
        monitor.Write(block);
        for (int i = 0; i < 60 && output.Written.Count == 0; i++)
        {
            await Task.Delay(10);
        }

        output.Written.Should().NotBeEmpty();
        output.Written.Take(960).Should().OnlyContain(s => s > 0.4f && s < 0.6f, "the monitor applies its volume in software");

        monitor.SetMuted(true);
        int before = output.Written.Count;
        monitor.Write(block);
        await Task.Delay(80);
        output.Written.Count.Should().Be(before, "nothing plays while the station is transmitting");

        monitor.SetMuted(false);
        monitor.Write(block);
        for (int i = 0; i < 60 && output.Written.Count == before; i++)
        {
            await Task.Delay(10);
        }

        output.Written.Count.Should().BeGreaterThan(before);
    }

    private sealed class ThrowingOutput(int sampleRate) : IAudioOutput, IDisposable
    {
        public int SampleRate { get; } = sampleRate;

        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Write(ReadOnlySpan<float> samples) => throw new IOException("the device went away");

        public void Drain()
        {
        }

        public void Dispose() => Disposed.TrySetResult();
    }

    private sealed class BlockingOutput(int sampleRate) : IAudioOutput, IDisposable
    {
        private int _inWrite;
        private int _disposedDuringWrite;

        public int SampleRate { get; } = sampleRate;

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool DisposedDuringWrite => Volatile.Read(ref _disposedDuringWrite) != 0;

        public void Write(ReadOnlySpan<float> samples)
        {
            Interlocked.Exchange(ref _inWrite, 1);
            Entered.TrySetResult();
            Release.Task.GetAwaiter().GetResult();
            Interlocked.Exchange(ref _inWrite, 0);
        }

        public void Drain()
        {
        }

        public void Dispose()
        {
            if (Volatile.Read(ref _inWrite) != 0)
            {
                Volatile.Write(ref _disposedDuringWrite, 1);
            }

            Disposed.TrySetResult();
        }
    }

    private sealed class CollectingOutput(int sampleRate) : IAudioOutput, IDisposable
    {
        public int SampleRate { get; } = sampleRate;

        public ConcurrentQueue<float> Written { get; } = new();

        public void Write(ReadOnlySpan<float> samples)
        {
            foreach (float sample in samples)
            {
                Written.Enqueue(sample);
            }
        }

        public void Drain()
        {
        }

        public void Dispose()
        {
        }
    }
}