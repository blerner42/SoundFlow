using SoundFlow.Interfaces;
using SoundFlow.Synthesis.Interfaces;
using SoundFlow.Synthesis.Voices;

namespace SoundFlow.Synthesis.Generators;

/// <summary>
/// An IGenerator that plays back audio from a sample buffer, with pitch shifting.
/// </summary>
internal sealed class SamplerGenerator : IGenerator
{
    private readonly float[] _sampleData;
    private readonly int _rootNoteNumber;
    private readonly double _tuneFactor;
    private readonly bool _isLooping;
    private readonly int _loopStart;
    private readonly int _loopEnd;
    private readonly int _loopLength;
    private double _readPosition;

    /// <summary>
    /// Initializes a new instance of the <see cref="SamplerGenerator"/> class.
    /// </summary>
    /// <param name="sampleData">The raw audio data of the sample.</param>
    /// <param name="rootNoteNumber">The MIDI note number at which the sample plays at its original pitch.</param>
    /// <param name="isLooping">Whether the sample should loop.</param>
    /// <param name="loopStart">The first sample of the loop region (SF2 StartLoop).</param>
    /// <param name="loopEnd">One past the last sample of the loop region (SF2 EndLoop).</param>
    /// <param name="tuneCents">Additional pitch offset in cents (zone tuning + sample pitch correction).</param>
    public SamplerGenerator(float[] sampleData, int rootNoteNumber, bool isLooping, int loopStart, int loopEnd, int tuneCents = 0)
    {
        _sampleData = sampleData;
        _rootNoteNumber = rootNoteNumber;
        _tuneFactor = Math.Pow(2.0, tuneCents / 1200.0);
        _readPosition = 0;

        // Only loop when the region is valid and lies within the sample. This guards against
        // malformed SF2 loop points and keeps the read position safely in bounds.
        _loopStart = Math.Max(0, loopStart);
        _loopEnd = Math.Min(loopEnd, sampleData.Length);
        _isLooping = isLooping && _loopStart < _loopEnd && _loopEnd <= sampleData.Length;
        _loopLength = _loopEnd - _loopStart;
    }

    /// <inheritdoc />
    public int Generate(Span<float> buffer, VoiceContext context)
    {
        var rootFrequency = 440.0 * Math.Pow(2.0, (_rootNoteNumber - 69.0) / 12.0);
        var playbackRate = context.Frequency / rootFrequency * _tuneFactor;

        for (var i = 0; i < buffer.Length; i++)
        {
            // While looping, keep the read position inside the SF2 loop region
            // [loopStart, loopEnd) so we repeat only the sustain portion. The previous
            // implementation wrapped on the whole sample length, which replayed the attack
            // transient on every wrap and was audible as the note "repeating" during decay.
            if (_isLooping)
            {
                while (_readPosition >= _loopEnd)
                    _readPosition -= _loopLength;
            }

            var index1 = (int)_readPosition;
            var index2 = index1 + 1;
            var fraction = (float)(_readPosition - index1);

            if (_isLooping)
            {
                // The interpolation partner of the final looped sample is the loop start.
                if (index2 >= _loopEnd) index2 = _loopStart;
            }
            else if (index2 >= _sampleData.Length)
            {
                buffer[i] = 0; // End of sample if not looping
                continue;
            }

            var sample1 = _sampleData[index1];
            var sample2 = _sampleData[index2];
            buffer[i] = sample1 + fraction * (sample2 - sample1); // Linear interpolation

            _readPosition += playbackRate;
        }

        return buffer.Length;
    }

    /// <inheritdoc />
    public void Reset()
    {
        _readPosition = 0;
    }
}
