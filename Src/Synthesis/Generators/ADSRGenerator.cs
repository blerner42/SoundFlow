using SoundFlow.Interfaces;
using SoundFlow.Structs;
using SoundFlow.Synthesis.Interfaces;
using SoundFlow.Synthesis.Voices;

namespace SoundFlow.Synthesis.Generators;

/// <summary>
/// An IGenerator that produces an Attack-Decay-Sustain-Release (ADSR) envelope signal.
/// Per the SoundFont/DLS volume-envelope model the attack is linear in amplitude, while the decay
/// and release are linear in DECIBELS (exponential in amplitude): the decay reaches the sustain
/// level over the decay time and the release reaches silence over the release time, both as a
/// geometric (per-sample multiply) ramp. A linear-in-amplitude release instead stays near full
/// level for most of its duration, which smears successive notes into each other.
/// </summary>
internal sealed class AdsrGenerator : IGenerator
{
    private enum EnvelopeState { Attack, Decay, Sustain, Release, Finished }

    // ~ -100 dB: treated as silence (the envelope is considered finished/empty below this).
    private const float MinLevel = 1e-5f;

    private readonly float _sampleRate;
    private readonly float _releaseTime;
    private readonly float _attackRate;   // linear amplitude increment per sample
    private readonly float _decayFactor;  // per-sample amplitude multiplier (linear in dB)
    private readonly float _sustainLevel;
    private float _releaseStep;           // per-sample release multiplier, set at NoteOff/Kill
    private float _currentLevel;
    private EnvelopeState _state;
    private bool _noteIsOn;

    /// <summary>
    /// Initializes a new instance of the <see cref="AdsrGenerator"/> class.
    /// </summary>
    /// <param name="format">The audio format, used to get the sample rate.</param>
    /// <param name="attackTime">Attack time in seconds.</param>
    /// <param name="decayTime">Decay time in seconds (peak to sustain level).</param>
    /// <param name="sustainLevel">Sustain level (0.0 to 1.0, amplitude).</param>
    /// <param name="releaseTime">Release time in seconds (current level to silence).</param>
    public AdsrGenerator(AudioFormat format, float attackTime, float decayTime, float sustainLevel, float releaseTime)
    {
        _sampleRate = format.SampleRate;
        _releaseTime = releaseTime;
        _sustainLevel = Math.Clamp(sustainLevel, 0.0f, 1.0f);

        // Attack stays linear in amplitude (convex in dB, per spec).
        _attackRate = attackTime > 0.001f ? 1.0f / (attackTime * _sampleRate) : float.MaxValue;

        // Decay is a geometric ramp from 1.0 down to the sustain level over the decay time (a
        // straight line in dB). With no sustain it ramps toward silence. A ~0 time drops instantly.
        _decayFactor = GeometricFactor(1.0f, MathF.Max(_sustainLevel, MinLevel), decayTime);

        _releaseStep = 0.0f; // assigned when the note is released
        _state = EnvelopeState.Attack;
        _currentLevel = 0.0f;
        _noteIsOn = true;
    }

    // Per-sample multiplier that moves `from` to `to` over `seconds` geometrically (linear in dB).
    // A non-positive/near-zero time, or a non-positive start, collapses to an immediate jump (0).
    private float GeometricFactor(float from, float to, float seconds)
        => seconds > 0.001f && from > MinLevel
            ? MathF.Pow(to / from, 1.0f / (seconds * _sampleRate))
            : 0.0f;

    /// <summary>
    /// Gets a value indicating whether the envelope has finished its release phase.
    /// </summary>
    public bool IsFinished => _state == EnvelopeState.Finished;

    /// <summary>
    /// Gets a value indicating if the envelope is in the release stage.
    /// </summary>
    public bool IsReleasing => _state == EnvelopeState.Release;

    /// <summary>
    /// Triggers the release phase of the envelope.
    /// </summary>
    public void NoteOff()
    {
        if (!_noteIsOn) return;
        _noteIsOn = false;
        // Geometric ramp from the current level to silence over the release time.
        _releaseStep = GeometricFactor(_currentLevel, MinLevel, _releaseTime);
        _state = EnvelopeState.Release;
    }

    /// <summary>
    /// Forces the envelope into a very fast (~1 ms) release to kill the sound quickly.
    /// </summary>
    public void Kill()
    {
        _noteIsOn = false;
        _releaseStep = GeometricFactor(_currentLevel, MinLevel, 0.001f);
        _state = EnvelopeState.Release;
    }

    /// <inheritdoc />
    public int Generate(Span<float> buffer, VoiceContext context)
    {
        for (var i = 0; i < buffer.Length; i++)
        {
            switch (_state)
            {
                case EnvelopeState.Attack:
                    _currentLevel += _attackRate;
                    if (_currentLevel >= 1.0f)
                    {
                        _currentLevel = 1.0f;
                        _state = EnvelopeState.Decay;
                    }
                    break;

                case EnvelopeState.Decay:
                    _currentLevel *= _decayFactor;
                    if (_sustainLevel > MinLevel)
                    {
                        if (_currentLevel <= _sustainLevel)
                        {
                            _currentLevel = _sustainLevel;
                            _state = EnvelopeState.Sustain;
                        }
                    }
                    else if (_currentLevel < MinLevel)
                    {
                        // No sustain (percussive): the note decays all the way to silence.
                        _currentLevel = 0.0f;
                        _state = EnvelopeState.Finished;
                    }
                    break;

                case EnvelopeState.Sustain:
                    // Level remains at _sustainLevel until NoteOff is called.
                    break;

                case EnvelopeState.Release:
                    _currentLevel *= _releaseStep;
                    if (_currentLevel < MinLevel)
                    {
                        _currentLevel = 0.0f;
                        _state = EnvelopeState.Finished;
                    }
                    break;

                case EnvelopeState.Finished:
                    _currentLevel = 0.0f;
                    break;
            }
            buffer[i] = _currentLevel;
        }
        return buffer.Length;
    }

    /// <inheritdoc />
    public void Reset()
    {
        _state = EnvelopeState.Attack;
        _currentLevel = 0.0f;
        _noteIsOn = true;
        _releaseStep = 0.0f;
    }
}
