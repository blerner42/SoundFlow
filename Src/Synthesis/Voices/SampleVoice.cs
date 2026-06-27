using System.Buffers;
using SoundFlow.Enums;
using SoundFlow.Midi.Structs;
using SoundFlow.Modifiers;
using SoundFlow.Structs;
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

    // SF2 low-pass filter (only when the instrument specifies one). The optional filter envelope
    // sweeps the cutoff by ModEnvToFilterCents over its own ADSR; without it the cutoff is static.
    private readonly Filter? _filter = BuildFilter(definition);
    private readonly AdsrGenerator? _filterEnvelope =
        definition is { UseFilter: true, ModEnvToFilterCents: not 0 }
            ? new AdsrGenerator(definition.Format, definition.ModEnvAttack, definition.ModEnvDecay,
                definition.ModEnvSustain, definition.ModEnvRelease)
            : null;

    // SF2 8.4.1 default modulator: MIDI note-on velocity -> initial attenuation, through the concave
    // negative-unipolar curve (SF2 8.2.4), 960 cB (96 dB) full range, summed onto the initial-attenuation
    // generator. The curve is constant for the note's lifetime, so it is folded into one linear gain
    // applied alongside the amp envelope. See ComputeGain.
    private readonly float _gain = ComputeGain(definition.InitialAttenuationDb, context.Velocity);

    // Per-note expression state for MPE
    private float _perNotePitchBend;

    private static Filter? BuildFilter(VoiceDefinition definition)
    {
        if (!definition.UseFilter) return null;
        return new Filter(new AudioFormat { SampleRate = definition.Format.SampleRate, Channels = 1 })
        {
            Type = FilterType.LowPass,
            Resonance = definition.FilterQ,
        };
    }

    // SF2 absolute cents -> Hz (8.176 Hz is the reference for 0 cents).
    private static float CentsToHz(float cents) => 8.176f * MathF.Pow(2.0f, cents / 1200.0f);

    // The per-note constant linear gain from the SF2 initial attenuation: the static generator value
    // (dB) plus the default velocity->attenuation modulator (SF2 8.4.1). The modulator's concave
    // negative-unipolar curve (SF2 8.2.4) is atten_cB = 960 * (-20/96) * log10(velocity^2 / 127^2),
    // i.e. atten_dB = 40 * log10(127 / velocity) for velocity 1..127, clamped to the modulator's 96 dB
    // range (so velocity 127 -> 0 dB, full level; lower velocities are progressively attenuated). Over
    // that range this is exactly a gain of (velocity/127)^2. gain = 10^(-(initialAtten + velAtten)/20).
    private static float ComputeGain(float initialAttenuationDb, int velocity)
    {
        var v = Math.Clamp(velocity, 1, 127);
        var velocityAttenuationDb = Math.Clamp(40f * MathF.Log10(127f / v), 0f, 96f);
        return MathF.Pow(10f, -(initialAttenuationDb + velocityAttenuationDb) / 20f);
    }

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
        float[]? filterEnvBuffer = null;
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

            Span<float> filterEnv = default;
            if (_filter != null)
            {
                if (_filterEnvelope != null)
                {
                    filterEnvBuffer = ArrayPool<float>.Shared.Rent(frameCount);
                    filterEnv = filterEnvBuffer.AsSpan(0, frameCount);
                    _filterEnvelope.Generate(filterEnv, renderContext);
                }
                else
                {
                    // Static cutoff: set once (avoids recomputing biquad coefficients every frame).
                    _filter.CutoffFrequency = Math.Clamp(CentsToHz(definition.FilterCutoffCents), 20f, 20000f);
                }
            }

            for (var j = 0; j < frameCount; j++)
            {
                var sample = mono[j];
                if (_filter != null)
                {
                    if (_filterEnvelope != null)
                        _filter.CutoffFrequency = Math.Clamp(
                            CentsToHz(definition.FilterCutoffCents + definition.ModEnvToFilterCents * filterEnv[j]),
                            20f, 20000f);
                    sample = _filter.ProcessSample(sample, 0);
                }

                sample *= ampEnv[j] * _gain;
                var baseIndex = j * channels;
                for (var c = 0; c < channels; c++)
                    buffer[baseIndex + c] = sample;
            }
        }
        finally
        {
            if (monoBuffer != null) ArrayPool<float>.Shared.Return(monoBuffer);
            if (ampEnvBuffer != null) ArrayPool<float>.Shared.Return(ampEnvBuffer);
            if (filterEnvBuffer != null) ArrayPool<float>.Shared.Return(filterEnvBuffer);
        }
    }

    public void NoteOff()
    {
        _ampEnvelope.NoteOff();
        _filterEnvelope?.NoteOff();
    }

    public void Kill()
    {
        _ampEnvelope.Kill();
        _filterEnvelope?.Kill();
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