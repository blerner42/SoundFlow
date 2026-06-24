using System.Buffers;
using SoundFlow.Midi.Structs;
using SoundFlow.Synthesis.Generators;
using SoundFlow.Synthesis.Instruments;
using SoundFlow.Synthesis.Interfaces;

namespace SoundFlow.Synthesis.Voices;

/// <summary>
/// A specialized IVoice implementation for playing back samples from a SoundFont.
/// </summary>
internal sealed class SampleVoice(VoiceDefinition definition, VoiceContext context) : IVoice
{
    private readonly AdsrGenerator _ampEnvelope = new(definition.Format, definition.AttackTime, definition.DecayTime, definition.SustainLevel, definition.ReleaseTime);
    private readonly SamplerGenerator _sampler = new(
        definition.Sample!.Data,
        // SF2 OverridingRootKey replaces the sample's own root key when present.
        rootNoteNumber: definition.RootKeyOverride >= 0 ? definition.RootKeyOverride : definition.Sample.RootKey,
        isLooping: definition.Sample.StartLoop < definition.Sample.EndLoop,
        loopStart: (int)definition.Sample.StartLoop,
        loopEnd: (int)definition.Sample.EndLoop,
        // Zone tuning plus the sample's own pitch correction (both in cents).
        tuneCents: definition.TuneCents + definition.Sample.Correction
    );

    // Per-note expression state for MPE
    private float _perNotePitchBend;

    public int NoteNumber => context.NoteNumber;
    public int Velocity => context.Velocity;
    public bool IsFinished => _ampEnvelope.IsFinished;
    public bool IsReleasing => _ampEnvelope.IsReleasing;
    public bool IsSustained { get; set; }

    public void Render(Span<float> buffer)
    {
        // The output buffer is interleaved by channel ([L0,R0,L1,R1,...]); the device plays one
        // FRAME (channels slots) per sample period. So we must advance the sample once per frame and
        // copy that value to every channel. Stepping the sampler once per interleaved slot (the old
        // behavior) advanced it `channels` times per frame, playing every sample an octave high on
        // stereo output. Per-frame amp envelope + mono render keeps pitch correct; the channel-level
        // pan in MidiChannel.Render then balances the (currently identical) L/R values.
        var channels = Math.Max(1, definition.Format.Channels);
        var frameCount = buffer.Length / channels;

        float[]? monoBuffer = null;
        float[]? ampEnvBuffer = null;
        try
        {
            monoBuffer = ArrayPool<float>.Shared.Rent(frameCount);
            ampEnvBuffer = ArrayPool<float>.Shared.Rent(frameCount);
            var mono = monoBuffer.AsSpan(0, frameCount);
            var ampEnv = ampEnvBuffer.AsSpan(0, frameCount);

            // Apply pitch bend before generating samples
            var totalPitchBend = _perNotePitchBend + context.ChannelPitchBend;
            var frequencyMultiplier = MathF.Pow(2.0f, totalPitchBend / 12.0f);
            var renderContext = context with { Frequency = context.BaseFrequency * frequencyMultiplier };

            _sampler.Generate(mono, renderContext);
            _ampEnvelope.Generate(ampEnv, renderContext);

            for (var j = 0; j < frameCount; j++)
            {
                var sample = mono[j] * ampEnv[j];
                var baseIndex = j * channels;
                for (var c = 0; c < channels; c++)
                    buffer[baseIndex + c] = sample;
            }
        }
        finally
        {
            if (monoBuffer != null) ArrayPool<float>.Shared.Return(monoBuffer);
            if (ampEnvBuffer != null) ArrayPool<float>.Shared.Return(ampEnvBuffer);
        }
    }

    public void NoteOff()
    {
        _ampEnvelope.NoteOff();
    }

    public void Kill()
    {
        _ampEnvelope.Kill();
    }

    public void ProcessMidiControl(MidiMessage message, float channelPitchBend)
    {
        context.ChannelPitchBend = channelPitchBend;
    }

    public void SetPerNotePitchBend(float semitones)
    {
        _perNotePitchBend = semitones;
    }

    public void SetPerNotePressure(float value)
    {
        // Sample-based voices do not typically respond to pressure by default.
    }

    public void SetPerNoteTimbre(float value)
    {
        // Sample-based voices do not typically respond to timbre by default.
    }
}