using System.Collections.Concurrent;
using M0LTE.Radio.Audio;
using PdnWin.Core.Stations;

namespace PdnWin.Core.Tests;

public class RxAudioMonitorTests
{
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