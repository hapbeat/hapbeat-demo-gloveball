using System;
using Hapbeat;
using UnityEngine;

namespace GloveBallDemo.Runtime
{
    /// <summary>Every gameplay moment that is worth feeling. Phase 3 binds these to Hapbeat events.</summary>
    public enum DemoHapticEvent
    {
        LeftGrab,
        RightGrab,
        LeftRelease,
        RightRelease,
        LeftArmCollide,
        RightArmCollide,
        BodyCollide,
        LeftChargeLoop,
        RightChargeLoop,
        TargetHit,
        LauncherHit,
        LauncherStunned,
        BallIncomingWarning,
        WaveStarted,
        WaveCleared,
        GameOver,
        BowlingLeftImpact, BowlingRightImpact, BowlingBodyImpact,
        VolleyballLeftImpact, VolleyballRightImpact, VolleyballBodyImpact,
        FoamLeftImpact, FoamRightImpact, FoamBodyImpact,
        BasketballLeftImpact, BasketballRightImpact, BasketballBodyImpact,
        PerforatedLeftImpact, PerforatedRightImpact, PerforatedBodyImpact,
        /// <summary>Volley: a jump's takeoff and landing, at the neck (Studio library landing clip).</summary>
        Landing,
    }

    [Serializable]
    public class HapticEventBinding
    {
        public DemoHapticEvent Event;
        public AudioClip Clip;
        [Range(0f, 1f)] public float Volume = 1f;
    }

    /// <summary>One gameplay event routed to the Hapbeat trigger that plays it.</summary>
    [Serializable]
    public class HapbeatEventBinding
    {
        public DemoHapticEvent Event;
        public HapbeatUnityEventTrigger Trigger;
    }

    [Serializable]
    public class HapbeatLoopBinding
    {
        public DemoHapticEvent Event;
        public HapbeatSequenceTrigger Trigger;
    }

    /// <summary>
    /// Single funnel for gameplay feedback: sound out of the speakers, haptics out to the
    /// Hapbeat device. Every gameplay script reports here and none of them know that either
    /// destination exists.
    ///
    /// The haptic side goes through the SDK's own trigger components rather than calling
    /// HapbeatManager directly, so the events stay editable in the EventMap window - gain,
    /// clip and target can be retuned without touching code.
    /// </summary>
    public class HapticEventRelay : MonoBehaviour
    {
        [SerializeField] private HapticEventBinding[] _bindings = Array.Empty<HapticEventBinding>();
        [SerializeField] private AudioSource _audioSource;
        [SerializeField] private bool _verboseLog;

        [Header("Hapbeat")]
        [SerializeField] private HapbeatEventBinding[] _hapbeatBindings = Array.Empty<HapbeatEventBinding>();

        [SerializeField] private HapbeatLoopBinding[] _loopBindings = Array.Empty<HapbeatLoopBinding>();

        public static HapticEventRelay Instance { get; private set; }

        /// <summary>
        /// Participant/operator haptics switch (Demo Session). Off suppresses every Hapbeat send from
        /// this relay; sound and the diagnostic event stream are unchanged.
        /// </summary>
        public static bool HapticsEnabled { get; private set; } = true;

        /// <summary>Turning off also stops whatever is already playing, including held-ball loops.</summary>
        public static void SetHapticsEnabled(bool enabled)
        {
            HapticsEnabled = enabled;
            if (!enabled && DemoHapticsGate.LiveSendEnabled)
            {
                HapbeatManager.Instance?.StopAll();
            }
        }
        private BallImpactBindings _ballImpactBindings;
        private readonly AudioSource[] _impactVoices = new AudioSource[8];
        private int _nextImpactVoice;

        /// <summary>Subscribed by diagnostics (batch smoke runs) to observe the event stream.</summary>
        public event Action<DemoHapticEvent, Vector3, float> EventReported;

        /// <summary>Observes audio-only requests without requiring an AudioSource or playing a clip.</summary>
        public event Action<DemoHapticEvent, Vector3, float> AudioRequested;

        private readonly System.Collections.Generic.HashSet<DemoHapticEvent> _activeLoops = new System.Collections.Generic.HashSet<DemoHapticEvent>();

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(this);
                return;
            }

            Instance = this;
            var impactPrefab = Resources.Load<GameObject>("BallImpactBindings");
            if (impactPrefab != null) _ballImpactBindings = Instantiate(impactPrefab, transform).GetComponent<BallImpactBindings>();
            if (_audioSource == null)
            {
                _audioSource = GetComponent<AudioSource>();
            }
        }

        private void OnDestroy()
        {
            if (Instance == this)
            {
                Instance = null;
            }
        }

        public static void Report(DemoHapticEvent evt, Vector3 position, float gain = 1f)
        {
            if (Instance != null)
            {
                Instance.ReportInstance(evt, position, gain);
            }
        }

        public static void ReportBallImpact(Ball ball, DemoHapticEvent surface, Vector3 position)
            => ReportBallImpact(ball, surface, position, 1f);

        /// <summary>Impact whose haptic gain and sound volume follow how hard this contact was (1 = nominal).</summary>
        public static void ReportBallImpact(Ball ball, DemoHapticEvent surface, Vector3 position, float strength)
        {
            if (Instance != null && ball.Feel != null && ball.Feel.ImpactClip != null)
            {
                Instance.AudioRequested?.Invoke(ball.ImpactEvent(surface), position, ball.Feel.ImpactVolume * strength);
                if (Instance._audioSource != null)
                {
                    Instance.PlayBallSound(ball.Feel, position, strength);
                }
            }
            else PlayAudioOnly(surface, position, strength);
            ReportHapticOnly(ball.ImpactEvent(surface), position, strength);
        }

        private void PlayBallSound(BallFeel feel, Vector3 position, float strength = 1f)
        {
            // Independent voices: a new impact must not retune a sound already playing.
            int index = _nextImpactVoice;
            for (int i = 0; i < _impactVoices.Length; i++)
            {
                int candidate = (_nextImpactVoice + i) % _impactVoices.Length;
                if (_impactVoices[candidate] == null || !_impactVoices[candidate].isPlaying)
                { index = candidate; break; }
            }
            var voice = _impactVoices[index];
            if (voice == null)
            {
                var go = new GameObject("Ball impact voice " + index);
                go.transform.SetParent(transform, false);
                voice = go.AddComponent<AudioSource>();
                voice.playOnAwake = false;
                _impactVoices[index] = voice;
            }
            _nextImpactVoice = (index + 1) % _impactVoices.Length;
            voice.Stop();
            voice.outputAudioMixerGroup = _audioSource.outputAudioMixerGroup;
            voice.spatialBlend = _audioSource.spatialBlend;
            voice.rolloffMode = _audioSource.rolloffMode;
            voice.minDistance = _audioSource.minDistance;
            voice.maxDistance = _audioSource.maxDistance;
            voice.dopplerLevel = _audioSource.dopplerLevel;
            voice.mute = _audioSource.mute;
            voice.transform.position = position;
            voice.clip = feel.ImpactClip;
            voice.pitch = BallFeel.SampleRange(feel.ImpactPitchRange, UnityEngine.Random.value, .1f, 3f);
            voice.volume = Mathf.Clamp01(_audioSource.volume * feel.ImpactVolume * strength *
                BallFeel.SampleRange(feel.ImpactVolumeRange, UnityEngine.Random.value, 0f, 1f));
            GameAudioTap.Play(voice);
            voice.Play();
        }

        public void ReportInstance(DemoHapticEvent evt, Vector3 position, float gain)
        {
            if (_verboseLog)
            {
                Debug.Log($"[Haptic] {evt} gain={gain:0.00} at {position}");
            }

            PlayAudioOnlyInstance(evt, position, gain);
            ReportHapticOnlyInstance(evt, position, gain);
        }

        /// <summary>Reports an event to Hapbeat and diagnostics without requesting its audio clip.</summary>
        public static void ReportHapticOnly(DemoHapticEvent evt, Vector3 position, float gain = 1f)
        {
            if (Instance != null) Instance.ReportHapticOnlyInstance(evt, position, gain);
        }

        /// <summary>
        /// Haptic only, streamed at <paramref name="streamGain"/> whatever the event entry's own gain (it is divided out):
        /// a light cue on a clip that other events use at their own level.
        /// </summary>
        public static void ReportHapticAtGain(DemoHapticEvent evt, Vector3 position, float streamGain)
        {
            if (Instance == null) return;
            var trigger = Instance.FindTrigger(evt);
            var entry = trigger != null ? trigger.ResolveEntry() : null;
            float baseline = entry != null ? entry.GetEffectiveGain() : 1f;
            ReportHapticOnly(evt, position, baseline > 1e-3f ? streamGain / baseline : 0f);
        }

        /// <summary>The audio clip and volume bound to <paramref name="evt"/>, for callers that play it on their own (e.g. 3D) source.</summary>
        public static bool TryGetClip(DemoHapticEvent evt, out AudioClip clip, out float volume)
        {
            clip = null; volume = 0f;
            if (Instance == null || Instance._bindings == null) return false;
            foreach (var binding in Instance._bindings)
            {
                if (binding == null || binding.Event != evt || binding.Clip == null) continue;
                clip = binding.Clip; volume = binding.Volume; return true;
            }
            return false;
        }

        /// <summary>Requests only the event's bound audio clip; no Hapbeat trigger is fired.</summary>
        public static void PlayAudioOnly(DemoHapticEvent evt, Vector3 position, float gain = 1f)
        {
            if (Instance != null) Instance.PlayAudioOnlyInstance(evt, position, gain);
        }

        private void ReportHapticOnlyInstance(DemoHapticEvent evt, Vector3 position, float gain)
        {
            FireHapbeat(evt, gain);
            EventReported?.Invoke(evt, position, gain);
        }

        private void PlayAudioOnlyInstance(DemoHapticEvent evt, Vector3 position, float gain)
        {
            AudioRequested?.Invoke(evt, position, gain);
            PlayClip(evt, position, gain);
        }

        /// <summary>
        /// Hands the event to its Hapbeat trigger. The gain the gameplay reported becomes the
        /// trigger's multiplier, so the EventMap keeps the absolute level and the game only ever
        /// says how hard this particular instance was.
        /// </summary>
        private void FireHapbeat(DemoHapticEvent evt, float gain)
        {
            // Batch verification runs report and count events but must not put them on the wire;
            // see DemoHapticsGate.
            if (!DemoHapticsGate.LiveSendEnabled || !HapticsEnabled)
            {
                Debug.Log($"[HapticFire] {evt} not sent (live={DemoHapticsGate.LiveSendEnabled} haptics={HapticsEnabled})");
                return;
            }

            var trigger = FindTrigger(evt);
            if (trigger == null)
            {
                Debug.Log($"[HapticFire] {evt} not sent (no trigger)");
                return;
            }

            trigger.GainMultiplier = Mathf.Clamp(gain, 0f, 2f);
            trigger.Fire();
            // Diagnostic (Volley spike / block felt weak): what each fire actually streams.
            var playback = trigger.ActivePlayback;
            Debug.Log(playback != null
                ? $"[HapticFire] {evt} asked={gain:F2} baseline={playback.BaselineGain:F2} streamGain={playback.Gain:F2} status={playback.Status}"
                : $"[HapticFire] {evt} asked={gain:F2} (command, no stream)");
        }

        /// <summary>Trigger bound to an event, or null. Used by the batch run to prove the wiring.</summary>
        public HapbeatUnityEventTrigger GetHapbeatTrigger(DemoHapticEvent evt) => FindTrigger(evt);

        public HapbeatSequenceTrigger GetLoopTrigger(DemoHapticEvent evt) => FindLoopTrigger(evt);

        private HapbeatUnityEventTrigger FindTrigger(DemoHapticEvent evt)
        {
            if (_ballImpactBindings != null && evt >= DemoHapticEvent.BowlingLeftImpact && evt <= DemoHapticEvent.PerforatedBodyImpact)
                return _ballImpactBindings.Find(evt);
            if (_hapbeatBindings == null)
            {
                return null;
            }

            foreach (var binding in _hapbeatBindings)
            {
                if (binding != null && binding.Event == evt)
                {
                    return binding.Trigger;
                }
            }

            return null;
        }

        /// <summary>Starts the held-ball loop. Repeated calls while active only update the gain.</summary>
        public static void BeginLoop(DemoHapticEvent evt, Vector3 position, float gain)
        {
            if (Instance == null)
            {
                return;
            }

            if (Instance._activeLoops.Add(evt))
            {
                Instance.ReportInstance(evt, position, gain);
                Instance.StartLoopHaptic(evt, gain);
                return;
            }
            UpdateLoop(evt, position, gain);
        }

        /// <summary>
        /// Gain modulation while the ball is held. The multiplier is pushed onto the stream that
        /// is already playing, so the hum swells with the hand instead of restarting.
        /// </summary>
        public static void UpdateLoop(DemoHapticEvent evt, Vector3 position, float gain)
        {
            if (Instance == null || !Instance._activeLoops.Contains(evt))
            {
                return;
            }

            var trigger = Instance.FindLoopTrigger(evt);
            if (trigger != null)
            {
                trigger.GainMultiplier = Mathf.Clamp(gain, 0f, 2f);
            }
            Instance.EventReported?.Invoke(evt, position, gain);
        }

        private void StartLoopHaptic(DemoHapticEvent evt, float gain)
        {
            if (!DemoHapticsGate.LiveSendEnabled || !HapticsEnabled)
            {
                return;
            }

            var trigger = FindLoopTrigger(evt);
            if (trigger == null)
            {
                return;
            }

            trigger.GainMultiplier = Mathf.Clamp(gain, 0f, 2f);
            trigger.Fire();
        }

        public static void EndLoop(DemoHapticEvent evt)
        {
            if (Instance == null || !Instance._activeLoops.Remove(evt))
            {
                return;
            }

            var trigger = Instance.FindLoopTrigger(evt);
            // While off, StopAll already ended the loop; nothing more is sent.
            if (trigger != null && DemoHapticsGate.LiveSendEnabled && HapticsEnabled)
            {
                trigger.Stop();
            }
        }

        private HapbeatSequenceTrigger FindLoopTrigger(DemoHapticEvent evt)
        {
            foreach (var binding in _loopBindings)
                if (binding != null && binding.Event == evt) return binding.Trigger;
            return null;
        }

        private void PlayClip(DemoHapticEvent evt, Vector3 position, float gain)
        {
            if (_bindings == null || _audioSource == null)
            {
                return;
            }

            foreach (var binding in _bindings)
            {
                if (binding == null || binding.Event != evt || binding.Clip == null)
                {
                    continue;
                }

                // One shared source keeps the voice count bounded on Quest.
                _audioSource.transform.position = position;
                GameAudioTap.OneShot(_audioSource, binding.Clip, Mathf.Clamp01(binding.Volume * gain));
                _audioSource.PlayOneShot(binding.Clip, Mathf.Clamp01(binding.Volume * gain));
                return;
            }
        }
    }
}
