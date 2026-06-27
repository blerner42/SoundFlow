using SoundFlow.Components;
using SoundFlow.Interfaces;
using SoundFlow.Metadata.SoundFont;
using SoundFlow.Structs;
using SoundFlow.Synthesis.Interfaces;
using SoundFlow.Synthesis.Voices;

namespace SoundFlow.Synthesis.Instruments;

/// <summary>
/// A factory class that defines how to construct a synthesizer voice.
/// It encapsulates the generator chain and parameters for a specific sound.
/// </summary>
public class VoiceDefinition
{
    internal readonly AudioFormat Format;

    // Parameters for the voice
    internal readonly Oscillator.WaveformType OscillatorType;
    internal readonly int Unison;
    internal readonly float Detune;
    internal readonly float AttackTime;
    internal readonly float DecayTime;
    internal readonly float SustainLevel;
    internal readonly float ReleaseTime;
    internal readonly bool UseFilter;

    // Sample-based parameters
    internal SampleData? Sample;

    // Effective root key for the sample (SF2 OverridingRootKey; -1 means use Sample.RootKey),
    // and additional tuning in cents (zone CoarseTune*100 + FineTune) applied to playback pitch.
    internal int RootKeyOverride = -1;
    internal int TuneCents;

    // SF2 initial attenuation generator value, in dB (the centibel generator amount / 10; default 0).
    // The default velocity->attenuation modulator (SF2 8.4.1) is summed onto this to form the voice's
    // constant gain. Previously the parsed value lived only on the (unused) VoiceMapping and was dropped.
    internal float InitialAttenuationDb;

    // SF2 low-pass filter, applied only when UseFilter is set. Cutoff is in absolute cents
    // (Hz = 8.176 * 2^(cents/1200); 13500 ≈ 20 kHz ≈ effectively open). FilterQ is the biquad
    // quality factor (0.707 = Butterworth / no resonance).
    internal float FilterCutoffCents = 13500f;
    internal float FilterQ = 0.707f;

    // Filter (modulation) envelope: its peak influence on the cutoff in cents (SF2 ModEnvToFilterFc)
    // plus the mod-envelope ADSR (times in seconds, sustain as a 0..1 level). Only used when
    // ModEnvToFilterCents != 0; otherwise the filter cutoff is static.
    internal int ModEnvToFilterCents;
    internal float ModEnvAttack;
    internal float ModEnvDecay;
    internal float ModEnvSustain = 1f;
    internal float ModEnvRelease;

    /// <summary>
    /// Initializes a new instance of the <see cref="VoiceDefinition"/> class.
    /// </summary>
    /// <param name="format">The audio format.</param>
    /// <param name="oscType">The waveform for the oscillator.</param>
    /// <param name="unison">The number of unison voices (oscillators) per note.</param>
    /// <param name="detune">The maximum detune amount for unison voices (e.g., 0.005 for 0.5%).</param>
    /// <param name="attack">Attack time in seconds.</param>
    /// <param name="decay">Decay time in seconds.</param>
    /// <param name="sustain">Sustain level (0-1).</param>
    /// <param name="release">Release time in seconds.</param>
    /// <param name="useFilter">Whether to apply a modulated low-pass filter to this voice.</param>
    public VoiceDefinition(
        AudioFormat format, 
        Oscillator.WaveformType oscType, 
        int unison, 
        float detune,
        float attack, 
        float decay, 
        float sustain, 
        float release,
        bool useFilter = false)
    {
        Format = format;
        OscillatorType = oscType;
        Unison = Math.Max(1, unison);
        Detune = detune;
        AttackTime = attack;
        DecayTime = decay;
        SustainLevel = sustain;
        ReleaseTime = release;
        UseFilter = useFilter;
    }

    /// <summary>
    /// Creates a new <see cref="IVoice"/> instance based on this definition.
    /// </summary>
    /// <param name="context">The context for the new voice.</param>
    /// <returns>A new, fully constructed IVoice.</returns>
    public IVoice CreateVoice(VoiceContext context)
    {
        // Prioritize sample-based generation if a sample is defined.
        if (Sample != null)
        {
            return new SampleVoice(this, context);
        }
        return new Voice(this, context);
    }
}