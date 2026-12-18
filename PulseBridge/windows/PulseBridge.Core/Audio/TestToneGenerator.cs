namespace PulseBridge.Core.Audio;

/// <summary>
/// Deterministic 1 kHz stereo sine wave generator for end-to-end audio pipeline verification.
/// </summary>
public sealed class TestToneGenerator
{
    private readonly int _sampleRate;
    private readonly double _frequencyHz;
    private readonly double _amplitude;
    private double _phaseRadians;

    public TestToneGenerator(int sampleRate = 48000, double frequencyHz = 1000.0, double amplitude = 0.20)
    {
        _sampleRate = sampleRate;
        _frequencyHz = frequencyHz;
        _amplitude = amplitude;
    }

    public void FillInterleavedStereoPcm16(Span<short> dest, int frames)
    {
        double phaseStep = 2.0 * Math.PI * _frequencyHz / _sampleRate;
        double twoPi = 2.0 * Math.PI;

        for (int i = 0; i < frames; i++)
        {
            short sample = (short)Math.Round(Math.Sin(_phaseRadians) * _amplitude * short.MaxValue);
            dest[i * 2] = sample;
            dest[i * 2 + 1] = sample;

            _phaseRadians += phaseStep;
            if (_phaseRadians >= twoPi)
            {
                _phaseRadians -= twoPi;
            }
        }
    }

    public void Reset() => _phaseRadians = 0.0;
}
