using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using GloveBallDemo.Core;
using GloveBallDemo.Runtime;
using Hapbeat.Scene;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEditor.XR.Management;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.LowLevel;
using UnityEngine.PlayerLoop;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using Object = UnityEngine.Object;

namespace GloveBallDemo.Editor
{
    /// <summary>
    /// The Scene recording of Volley (Hapbeat Studio's Scene tab; the demo page's PV is cut from it): a scripted player in
    /// VolleyBlock-codex.unity, rendered at a fixed 30 fps from the player's eye at 1280x720 (no sound, nothing sent to
    /// Hapbeat devices, no slow motion). The game's own tutorial (VolleyTutorial), course by course from its first step, as
    /// it runs on the headset: RECEIVE (their practice serves to the player's spot at the back, a pass a teammate can set),
    /// then SPIKE + BLOCK (a spike into their court, then a block); the tutorial places the player, launches the balls,
    /// judges the reps and speaks; the script only moves the player's hands and head. A take that fires anything outside
    /// its expect / allow cues fails the check.
    ///
    /// There is no headset, and VolleyDrillController's own Update / FixedUpdate are gated on an XR head device, so the
    /// drill is disabled and those two methods are replicated here (tracking forced ready) through PlayerLoop systems,
    /// calling the drill's own private members by reflection. The rally (VolleyAerialSequence), the balls (Rigidbody
    /// physics), the contacts (the same swept-box test, SpikeShot / BlockShot / ReturnForBall / OverrideTouchVelocity),
    /// the set hold, the forearms, the haptics and all NPCs are the game's own code. The jump is the game's AUTO JUMP
    /// option (SetBeginnerBlock), so a jump starts when the rally schedules it.
    /// Every haptic the game reports (<see cref="HapticEventRelay.EventReported"/>) goes to the recording log
    /// (hapbeat-contracts specs/scene-recording.md section 5, <see cref="HapbeatSceneLog"/>) under its cue table name
    /// (Assets/GloveBallDemo/Haptics/volley-cues.json: the event without its side, its side as the hand).
    /// Writes Saved/HapticRecord/frames/f&lt;frame&gt;.png and Saved/HapticRecord/events.jsonl; `hapbeat-helper scene session`
    /// (hapbeat-scene.json) checks them against the cue table and builds Saved/HapticViewer.
    /// Ported from the October showcase capture (workspace dev-notes/devtools-site/showcase-capture/volley).
    ///
    /// Safety: batch mode without -gbHapticsLive makes DemoHapticsGate switch the SDK off; every HapbeatManager GameObject
    /// is also deactivated before Play and the run aborts if one is alive. Audio: editor master mute, AudioListener at
    /// volume 0, every AudioSource muted each frame (the listener is not paused: the game's music waits for that). Every
    /// sound the game starts (GameAudioTap) goes to game-audio.jsonl as the player would hear it. XR loader start is off in memory for the run (restored).
    ///
    /// Run: Unity -batchmode -projectPath &lt;project&gt; -executeMethod GloveBallDemo.Editor.VolleyHapticRecord.Run
    /// (with graphics, without -quit: play mode keeps the editor loop ticking and this exits the editor itself).
    /// Scripts/record-haptic-clips.ps1 runs it and the session.
    /// </summary>
    [InitializeOnLoad]
    public static class VolleyHapticRecord
    {
        public const string Project = "volley";
        public const string ScenePath = "Assets/GloveBallDemo/Scenes/VolleyBlock-codex.unity";
        public const int Fps = 30;
        public const int Width = 1280;
        public const int Height = 720;
        public const int Seed = 7;
        private const string ActiveKey = "GloveBallDemo.HapticRecord.Active";
        private const string RestoreXrKey = "GloveBallDemo.HapticRecord.RestoreXR";
        private const string RestoreMuteKey = "GloveBallDemo.HapticRecord.RestoreMute";
        private const double StartupDelaySeconds = 6;
        private const float RealtimeCap = 1800f;
        private static double _startup;
        private static bool _initialized;
        private static bool _finished;
        private static float _startRealtime;
        private static VolleyRecordDirector _director;
        private static PlayerLoopSystem _originalLoop;
        private static bool _loopInstalled;

        static VolleyHapticRecord()
        {
            // Entering play mode reloads the domain; re-attach.
            if (SessionState.GetBool(ActiveKey, false)) Hook();
        }

        private static void Hook()
        {
            EditorApplication.update -= OnUpdate;
            EditorApplication.update += OnUpdate;
        }

        public static void Run()
        {
            if (DemoHapticsGate.LiveSendEnabled)
            {
                Debug.LogError($"HAPTIC_RECORD_FAILED: live haptics would be sent in this session ({DemoHapticsGate.LiveArgument}); refusing to run");
                EditorApplication.Exit(40);
                return;
            }

            // No native OpenXR in the automated Play session: in memory only (record-haptic-clips.ps1 also restores the asset bytes).
            var xr = XRGeneralSettingsPerBuildTarget.XRGeneralSettingsForBuildTarget(BuildTargetGroup.Standalone);
            SessionState.SetBool(RestoreXrKey, xr != null && xr.InitManagerOnStart);
            if (xr != null) xr.InitManagerOnStart = false;
            SessionState.SetBool(RestoreMuteKey, EditorUtility.audioMasterMute);
            EditorUtility.audioMasterMute = true;
            EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);
            // In memory only (the scene is never saved).
            foreach (var m in Object.FindObjectsByType<Hapbeat.HapbeatManager>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                m.gameObject.SetActive(false);
            foreach (var a in Object.FindObjectsByType<AudioSource>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                a.mute = true;
            // The takes start the tutorial themselves (each course on the recording's frame), not the first start.
            foreach (var t in Object.FindObjectsByType<VolleyTutorial>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                t.StartOnLaunch = false;
            SessionState.SetBool(ActiveKey, true);
            Hook();
            _startup = EditorApplication.timeSinceStartup;
            EditorApplication.update += EnterAfterStartup;
        }

        private static void EnterAfterStartup()
        {
            if (EditorApplication.isCompiling || EditorApplication.isUpdating || EditorApplication.timeSinceStartup - _startup < StartupDelaySeconds) return;
            EditorApplication.update -= EnterAfterStartup;
            EditorApplication.isPlaying = true;
        }

        private static void OnUpdate()
        {
            if (_finished || !SessionState.GetBool(ActiveKey, false) || !EditorApplication.isPlaying) return;
            if (EditorApplication.isPaused) EditorApplication.isPaused = false;
            // Batch mode does not render, so step the player loop explicitly.
            EditorApplication.QueuePlayerLoopUpdate();
            AudioListener.volume = 0f;
            if (_initialized)
            {
                if (Time.realtimeSinceStartup - _startRealtime > RealtimeCap) Finish("wall-clock cap reached", 31);
                else if (_director != null && _director.Done && _director.Flushed) Finish(_director.Failed ? "failed" : "done", _director.Failed ? 32 : 0);
                return;
            }

            if (Time.frameCount < 4) return; // let Awake / Start run (rally wiring) before taking over
            var drill = Object.FindAnyObjectByType<VolleyDrillController>();
            if (drill == null || drill.Aerial == null) return;
            _initialized = true;
            _startRealtime = Time.realtimeSinceStartup;
            try
            {
                AudioListener.volume = 0f;
                var managerLive = Object.FindObjectsByType<Hapbeat.HapbeatManager>(FindObjectsSortMode.None).Any(x => x.isActiveAndEnabled);
                var xrInstance = UnityEngine.XR.Management.XRGeneralSettings.Instance;
                var xrActive = xrInstance != null && xrInstance.Manager != null && xrInstance.Manager.activeLoader != null;
                Debug.Log($"[HapticRecord] haptics live send: {(DemoHapticsGate.LiveSendEnabled ? "ON" : "OFF")}, active HapbeatManagers: {(managerLive ? "yes" : "0")}, batch={Application.isBatchMode}, audio listener muted, xrActive={xrActive}");
                if (managerLive || DemoHapticsGate.LiveSendEnabled)
                {
                    Debug.LogError("HAPTIC_RECORD_FAILED: haptics are not switched off; aborting so nothing is sent");
                    Finish("haptics not off", 41);
                    return;
                }

                if (xrActive)
                {
                    Debug.LogError("HAPTIC_RECORD_FAILED: an XR loader is active");
                    Finish("XR active", 42);
                    return;
                }

                // Fixed time step for the whole recording: frame i is game time i / Fps.
                Time.captureFramerate = Fps;
                _director = new VolleyRecordDirector(drill);
                InstallLoop();
            }
            catch (Exception e)
            {
                Debug.LogError("HAPTIC_RECORD_FAILED: " + e.Message);
                Debug.LogException(e);
                Finish("setup failed", 33);
            }
        }

        private struct RecordFixed { }
        private struct RecordUpdate { }
        private struct RecordPreLate { }
        private struct RecordRender { }

        private static void InstallLoop()
        {
            var loop = PlayerLoop.GetCurrentPlayerLoop();
            _originalLoop = loop;
            Insert(ref loop, typeof(FixedUpdate), typeof(FixedUpdate.ScriptRunBehaviourFixedUpdate), true, typeof(RecordFixed), () => Guard(d => d.OnFixed()));
            Insert(ref loop, typeof(Update), typeof(Update.ScriptRunBehaviourUpdate), false, typeof(RecordUpdate), () => Guard(d => d.OnUpdate()));
            Insert(ref loop, typeof(PreLateUpdate), typeof(PreLateUpdate.ScriptRunBehaviourLateUpdate), false, typeof(RecordPreLate), () => Guard(d => d.OnPreLate()));
            Insert(ref loop, typeof(PostLateUpdate), null, true, typeof(RecordRender), () => Guard(d => d.OnRender()));
            PlayerLoop.SetPlayerLoop(loop);
            _loopInstalled = true;
        }

        private static void Guard(Action<VolleyRecordDirector> action)
        {
            if (_finished || _director == null || _director.Done || !EditorApplication.isPlaying) return;
            try
            {
                action(_director);
            }
            catch (Exception e)
            {
                Debug.LogError("HAPTIC_RECORD_FAILED: " + e.Message);
                Debug.LogException(e);
                _director.Abort(e.Message);
            }
        }

        private static void Insert(ref PlayerLoopSystem root, Type phase, Type anchor, bool after, Type marker, PlayerLoopSystem.UpdateFunction fn)
        {
            var subs = root.subSystemList;
            for (var i = 0; i < subs.Length; i++)
            {
                if (subs[i].type != phase) continue;
                var list = subs[i].subSystemList.ToList();
                var index = anchor == null ? (after ? list.Count : 0) : list.FindIndex(s => s.type == anchor);
                if (index < 0) throw new InvalidOperationException("PlayerLoop anchor not found: " + anchor);
                if (anchor != null && after) index++;
                list.Insert(index, new PlayerLoopSystem { type = marker, updateDelegate = fn });
                subs[i].subSystemList = list.ToArray();
                root.subSystemList = subs;
                return;
            }

            throw new InvalidOperationException("PlayerLoop phase not found: " + phase);
        }

        private static void Finish(string why, int code)
        {
            if (_finished) return;
            _finished = true;
            Debug.Log($"[HapticRecord] finished ({why}) exitCode={code}");
            SessionState.SetBool(ActiveKey, false);
            EditorApplication.update -= OnUpdate;
            try { _director?.Close(); } catch (Exception e) { Debug.LogException(e); }
            if (_loopInstalled)
            {
                PlayerLoop.SetPlayerLoop(_originalLoop);
                _loopInstalled = false;
            }

            Time.captureFramerate = 0;
            var xr = XRGeneralSettingsPerBuildTarget.XRGeneralSettingsForBuildTarget(BuildTargetGroup.Standalone);
            if (xr != null) xr.InitManagerOnStart = SessionState.GetBool(RestoreXrKey, true);
            if (EditorApplication.isPlaying) EditorApplication.isPlaying = false;
            var restoreMute = SessionState.GetBool(RestoreMuteKey, false);
            EditorApplication.delayCall += () =>
            {
                EditorUtility.audioMasterMute = restoreMute;
                EditorApplication.Exit(code);
            };
        }

        /// <summary>
        /// The cue table name of a haptic event and the hand that acted: the event without its Left / Right part in snake
        /// case (VolleyballLeftImpact: volleyball_impact, left; VolleyballBodyImpact: volleyball_body_impact, no hand;
        /// Landing: landing).
        /// </summary>
        public static (string cue, string hand) CueOf(DemoHapticEvent evt)
        {
            var name = evt.ToString();
            string hand = null;
            if (name.Contains("Left")) { hand = "left"; name = name.Replace("Left", ""); }
            else if (name.Contains("Right")) { hand = "right"; name = name.Replace("Right", ""); }
            return (Regex.Replace(name, "(?<!^)([A-Z])", "_$1").ToLowerInvariant(), hand);
        }
    }

    /// <summary>Scripted player + the drill's replicated tick + offscreen recorder + the takes.</summary>
    internal sealed class VolleyRecordDirector
    {
        private const BindingFlags NP = BindingFlags.Instance | BindingFlags.NonPublic;
        private const BindingFlags SP = BindingFlags.Static | BindingFlags.NonPublic;
        private const float Fov = 70f;
        private const float HeadHeight = 1.62f;
        private const float SwingSpeed = 7f;
        private const float ServeSwingSpeed = 8.7f;
        private const float SpikeDelay = .04f;
        private const float ServeDelay = .03f;
        private const float PitchMax = 32f;
        private const float Lean = .2f;
        private const float SpikeDrop = .5f;
        /// <summary>No hand goes farther than this from the eye, measured on the floor plane (an arm's reach).</summary>
        private const float MaxReach = .75f;
        /// <summary>Where the body steps to: the contact point this far in front of the eye (receive platform, block hands).</summary>
        private const float ReceiveReach = .40f, BlockReach = .42f;
        /// <summary>The receive platform at least this far below the eye (waist to chest), not at the chin.</summary>
        private const float ReceiveDrop = .40f;
        private const float StepTime = .22f, StepSpeed = 2.2f, MaxStep = 1.6f;
        private const float BlockStepTime = .07f, BlockStepSpeed = 3f;
        /// <summary>The highest the eye looks around a block (the forearms come up from below to the hands at the top).</summary>
        private const float BlockPitchMax = 12f;

        private readonly VolleyDrillController _drill;
        private readonly VolleyAerialSequence _rally;
        private readonly VolleyTrackedHand _l, _r;
        private readonly Camera _cam;
        private readonly FieldInfo _fBall, _fAge, _fPrev, _fHave, _fLast, _fPrepared, _fSetHold, _fSwing, _fSwingIndex;
        private readonly MethodInfo _mLaunch, _mContact, _mContactBox, _mReport, _mTickSetHold, _mBeginSetHold, _mSwingVelocity, _mForearm, _mUpdateForearms;
        private readonly PropertyInfo _pForearmsActive, _pReturns;
        private readonly HapticEventRelay _relay;
        private AudioListener _listener;
        private StreamWriter _audioLog;
        private readonly Dictionary<AudioSource, (string id, float vol, float pitch)> _loops = new Dictionary<AudioSource, (string, float, float)>();
        private readonly SortedDictionary<string, int> _audioCounts = new SortedDictionary<string, int>();
        private readonly List<Task> _writes = new List<Task>();
        private readonly string _frames;
        private RenderTexture _target;
        private Texture2D _read;

        public bool Done;
        public bool Failed;
        /// <summary>The frame being made now (rendered at the end of this frame).</summary>
        public int Frame;
        private bool _recording;
        private float _stable;

        // Takes.
        private int _stage;
        private float _stageClock;
        private float _settled = -1f;
        private string _take;
        private string _tutorialStep;
        private HashSet<string> _takeExpect;
        private HashSet<string> _takeFired;
        private readonly Dictionary<VolleyAerialSequence.PlayerTouch, int> _touches = new Dictionary<VolleyAerialSequence.PlayerTouch, int>();
        private readonly SortedDictionary<string, int> _fired = new SortedDictionary<string, int>();
        private int _events;

        // Scripted player.
        private enum Plan { None, Spike, Block, Serve, Receive }
        private Plan _plan = Plan.None;
        private float _planContact;
        private Vector3 _planPoint, _swingDir;
        /// <summary>The ball's velocity at the strike's contact time (predicted with the point).</summary>
        private Vector3 _planVelocity;
        private bool _aimChosen;
        private float _simTime;
        /// <summary>Game time (Time.time) minus <see cref="_simTime"/>: a physics step's time on the script's clock.</summary>
        private float _timeOffset;
        private Vector3 _fixedL, _fixedR;
        private bool _haveFixedPose;
        private Vector3 _lookDir;
        private bool _haveLook;
        private Pose _prevL, _prevR;
        private bool _havePrevPose;
        private float _blockBlend, _headLean;
        /// <summary>The body's step on the floor (world), toward a receive or a block, back to the stance after it.</summary>
        private Vector3 _step, _stepVel;
        private float _receiveHeight;
        private bool _descentFound;
        /// <summary>The game's tutorial, run course by course from its first step (the recording's takes).</summary>
        private VolleyTutorial _tutorial;
        private bool _tutorialDone;
        private int _outcomeSerial;

        public bool Flushed
        {
            get
            {
                _writes.RemoveAll(t => t.IsCompleted);
                return _writes.Count == 0;
            }
        }

        public VolleyRecordDirector(VolleyDrillController drill)
        {
            _drill = drill;
            _rally = drill.Aerial;
            _l = drill.Left;
            _r = drill.Right;

            var t = typeof(VolleyDrillController);
            _fBall = t.GetField("_ball", NP);
            _fAge = t.GetField("_ballAge", NP);
            _fPrev = t.GetField("_previousBallPosition", NP);
            _fHave = t.GetField("_haveBallSample", NP);
            _fLast = t.GetField("_lastContact", NP);
            _fSetHold = t.GetField("_setHold", NP);
            _fSwing = t.GetField("_swing", NP);
            _fSwingIndex = t.GetField("_swingIndex", NP);
            _fPrepared = typeof(VolleyAerialSequence).GetField("_preparedBall", NP);
            _mLaunch = t.GetMethod("LaunchAerialBall", NP);
            _mContact = t.GetMethod("Contact", SP);
            _mContactBox = t.GetMethod("ContactBox", SP);
            _mReport = t.GetMethod("ReportHandImpactScaled", NP);
            _mTickSetHold = t.GetMethod("TickSetHold", NP);
            _mBeginSetHold = t.GetMethod("BeginSetHold", NP);
            _mSwingVelocity = t.GetMethod("SwingVelocity", NP);
            _mForearm = t.GetMethod("Forearm", NP);
            _mUpdateForearms = t.GetMethod("UpdateForearms", NP);
            _pForearmsActive = t.GetProperty("ForearmsActive", NP);
            _pReturns = t.GetProperty("Returns", BindingFlags.Instance | BindingFlags.Public);
            var members = new object[] { _fBall, _fAge, _fPrev, _fHave, _fLast, _fSetHold, _fSwing, _fSwingIndex, _fPrepared, _mLaunch, _mContact, _mContactBox, _mReport, _mTickSetHold, _mBeginSetHold, _mSwingVelocity, _mForearm, _mUpdateForearms, _pForearmsActive, _pReturns };
            if (members.Any(x => x == null)) throw new InvalidOperationException("a VolleyDrillController member the recording replicates is missing (renamed?)");

            _relay = HapticEventRelay.Instance;
            if (_relay == null) throw new InvalidOperationException("no HapticEventRelay");
            _relay.EventReported += OnHaptic;

            // Determinism.
            UnityEngine.Random.InitState(VolleyHapticRecord.Seed);

            // The game's tutorial, started by the takes (not at launch, so each course starts on the recording's frame), no menus.
            VolleyTutorial.SkipLaunchTutorial();
            foreach (var tutorial in Object.FindObjectsByType<VolleyTutorial>(FindObjectsSortMode.None))
                if (tutorial.Running != VolleyTutorial.Course.None) tutorial.Stop(false);
            _tutorial = Object.FindAnyObjectByType<VolleyTutorial>();
            if (_tutorial == null) throw new InvalidOperationException("no VolleyTutorial in the scene");
            _tutorial.Finished += _ => _tutorialDone = true;
            _rally.TurnRepResolved += (block, success) =>
                Debug.Log($"[HapticRecord] frame {Frame} rep {(block ? "block" : "spike")} success={success} step={_tutorial.Step} count={_tutorial.Count}");
            _rally.PointScored += (player, position) =>
                Debug.Log($"[HapticRecord] frame {Frame} point {(player ? "us" : "them")} at {position:F2} (from the net {Vector3.Dot(position - NetCentre, F):0.00} m, side {Vector3.Dot(position - NetCentre, Rt):0.00} m)");
            foreach (var menu in Object.FindObjectsByType<VolleyHandMenu>(FindObjectsSortMode.None)) menu.enabled = false;
            _rally.FaceShotChance = 0f;
            // AUTO JUMP (the game's option): the jump starts when the rally schedules it.
            _rally.SetBeginnerBlock(true);

            // Take over from the XR-gated components.
            drill.enabled = false;
            foreach (var h in new[] { _l, _r })
            {
                h.enabled = false;
                SetAuto(h, "Ready", true);
                SetAuto(h, "Source", "held");
                SetAuto(h, "Velocity", Vector3.zero);
                if (h.Visual != null) h.Visual.gameObject.SetActive(true);
            }

            _cam = drill.Head.GetComponent<Camera>();
            if (_cam == null) _cam = Camera.main;
            foreach (var b in _cam.GetComponents<Behaviour>())
                if (b != _cam && b.GetType().Name.Contains("TrackedPoseDriver")) b.enabled = false;
            var data = _cam.GetUniversalAdditionalCameraData();
            if (data != null)
            {
                data.antialiasing = AntialiasingMode.SubpixelMorphologicalAntiAliasing;
                data.antialiasingQuality = AntialiasingQuality.High;
            }

            _cam.transform.localPosition = new Vector3(0, HeadHeight, 0);

            // Hide what is not part of the experience on screen (debug status, tracking warning, menu).
            foreach (var name in new[] { "HapbeatStatus", "Volley Tracking Warning", "QuestMenu" })
                foreach (var go in Resources.FindObjectsOfTypeAll<GameObject>().Where(g => g.name == name && g.scene.IsValid()))
                    go.SetActive(false);
            // The drill's status line and the small yellow score / turn readout on the black board (debug-looking on video).
            if (drill.StatusText != null) drill.StatusText.enabled = false;
            if (drill.ScoreText != null) drill.ScoreText.enabled = false;
            // The hands keep the game's ghost material with an opaque, darker rim (it reads solid on video; October capture's ghostsolid).
            foreach (var res in Object.FindObjectsByType<VolleyHandModelResolver>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                if (res.Mesh == null) continue;
                var mats = res.Mesh.sharedMaterials.Select(m => m == null ? null : new Material(m)).ToArray();
                foreach (var m in mats)
                {
                    if (m == null || !m.HasProperty("_EdgeColor")) continue;
                    var main = m.HasProperty("_MainColor") ? m.GetColor("_MainColor") : new Color(.87f, .67f, .53f, 1f);
                    m.SetColor("_EdgeColor", new Color(main.r * .72f, main.g * .68f, main.b * .66f, 1f));
                    if (m.HasProperty("_EdgeHighlightPower")) m.SetFloat("_EdgeHighlightPower", 2.5f);
                    if (m.HasProperty("_FadeStart")) m.SetFloat("_FadeStart", .12f);
                    if (m.HasProperty("_FadeSize")) m.SetFloat("_FadeSize", .07f);
                }

                res.Mesh.sharedMaterials = mats;
                res.Mesh.shadowCastingMode = ShadowCastingMode.Off;
                Debug.Log($"[HapticRecord] hand {res.name} source={res.Source} mats={string.Join("|", mats.Select(m => m?.shader.name))}");
            }

            // Only volleyballs (the scene pool also launches other ball kinds at random).
            typeof(BallPool).GetField("_launchBallKinds", NP).SetValue(drill.Pool, new[] { BallKind.Volleyball });
            DynamicGI.UpdateEnvironment();

            GameAudioTap.Started += OnAudio;
            _listener = Object.FindAnyObjectByType<AudioListener>();

            var root = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            // hapbeat-scene.json frames: a folder of this recording's f<frame>.png only.
            _frames = Path.Combine(root, "Saved", "HapticRecord", "frames");
            Directory.CreateDirectory(_frames);
            foreach (var old in Directory.GetFiles(_frames, "f*.png")) File.Delete(old);
            _target = new RenderTexture(VolleyHapticRecord.Width, VolleyHapticRecord.Height, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1 };
            _target.Create();
            _read = new Texture2D(VolleyHapticRecord.Width, VolleyHapticRecord.Height, TextureFormat.RGB24, false);
            Debug.Log($"[HapticRecord] setup head={drill.Head.name} cam={_cam.name} court={drill.CourtFrame.position} mode={_rally.Mode} autoJump={_rally.BeginnerBlock}");
        }

        private static void SetAuto(object o, string prop, object v)
        {
            var f = o.GetType().GetField($"<{prop}>k__BackingField", NP);
            if (f == null) throw new InvalidOperationException("no backing field " + prop);
            f.SetValue(o, v);
        }

        private Vector3 F => Vector3.ProjectOnPlane(_drill.CourtFrame.forward, Vector3.up).normalized;
        private Vector3 Rt => Vector3.Cross(Vector3.up, F);

        private Vector3 NetCentre
        {
            get
            {
                var n = _drill.ReceiveNet != null ? _drill.ReceiveNet.transform.position : _drill.CourtFrame.position;
                n.y = _drill.CourtFrame.position.y;
                return n;
            }
        }

        private Ball ActiveBall => (Ball)_fBall.GetValue(_drill);

        private Ball VisibleBall
        {
            get
            {
                var b = ActiveBall;
                if (b != null && b.gameObject.activeInHierarchy) return b;
                var p = (Ball)_fPrepared.GetValue(_rally);
                if (p != null && p.gameObject.activeInHierarchy) return p;
                return null;
            }
        }

        private VolleySetHold SetHold => (VolleySetHold)_fSetHold.GetValue(_drill);

        private static float BallRadius(Ball ball)
        {
            var sphere = ball.GetComponent<SphereCollider>();
            return sphere != null ? sphere.radius * Mathf.Max(ball.transform.lossyScale.x, ball.transform.lossyScale.y, ball.transform.lossyScale.z) : .12f;
        }

        // ------------------------------------------------------------ haptics -> recording log

        private void OnHaptic(DemoHapticEvent evt, Vector3 position, float gain)
        {
            if (!_recording) return;
            var (cue, hand) = VolleyHapticRecord.CueOf(evt);
            HapbeatSceneLog.Cue(Frame, cue, hand, gain, note: $"{evt}{(_take != null ? $" ({_take})" : "")}");
            _fired[cue] = _fired.TryGetValue(cue, out var n) ? n + 1 : 1;
            _events++;
            _takeFired?.Add(cue);
            Debug.Log($"[HapticRecord] frame {Frame} cue {cue} hand {hand ?? "-"} gain {gain:0.000} {evt} phase={_rally.Phase}");
        }

        /// <summary>A part of the script: the cues it must (expect) and may (allow) fire.</summary>
        private void BeginTake(string label, string[] expect, string[] allow)
        {
            _take = label;
            _takeExpect = new HashSet<string>(expect);
            _takeFired = new HashSet<string>();
            _touches.Clear();
            _stageClock = 0f;
            _settled = -1f;
            HapbeatSceneLog.Take(Frame, label, expect, allow);
            Debug.Log($"[HapticRecord] take \"{label}\" from frame {Frame}");
        }

        private void EndTake()
        {
            HapbeatSceneLog.TakeEnd(Frame);
            var missing = _takeExpect.Where(c => !_takeFired.Contains(c)).ToList();
            Debug.Log($"[HapticRecord] take \"{_take}\" to frame {Frame}: fired {string.Join(", ", _takeFired.OrderBy(c => c))}; touches {string.Join(", ", _touches.Select(p => $"{p.Key}={p.Value}"))}");
            if (missing.Count > 0)
            {
                // scene session rejects the take as well (its expect); stop here so the log says why.
                var reason = $"take \"{_take}\" never fired {string.Join(", ", missing)}";
                HapbeatSceneLog.Fail(reason, Frame);
                throw new Exception(reason);
            }

            _take = null;
            _takeExpect = null;
            _takeFired = null;
        }

        private int Touches(VolleyAerialSequence.PlayerTouch touch) => _touches.TryGetValue(touch, out var n) ? n : 0;

        /// <summary>The takes, one step per frame (after the drill's Update).</summary>
        private void Script(float dt)
        {
            _stageClock += dt;
            if (_rally.OutcomeSerial != _outcomeSerial)
            {
                _outcomeSerial = _rally.OutcomeSerial;
                Debug.Log($"[HapticRecord] frame {Frame} outcome \"{_rally.Outcome}\" you={_rally.PlayerScore} opp={_rally.OpponentScore}");
            }

            if (_tutorial.Running != VolleyTutorial.Course.None && _tutorial.Step != _tutorialStep)
            {
                _tutorialStep = _tutorial.Step;
                Debug.Log($"[HapticRecord] frame {Frame} tutorial step {_tutorialStep} ({_tutorial.Running}, mode {_rally.Mode})");
            }

            switch (_stage)
            {
                case 0:
                    // RECEIVE's tutorial (PASS): their practice serves to the player's spot at the back, one pass a teammate can set.
                    _stable = 0f;
                    _recording = true;
                    Frame = 0;
                    HapbeatSceneLog.Begin(VolleyHapticRecord.Project, VolleyHapticRecord.Fps);
                    BeginAudioLog();
                    BeginTake("tutorial: receive", new[] { "volleyball_impact" }, new[] { "volleyball_body_impact", "landing" });
                    _tutorialDone = false;
                    _tutorial.Begin(VolleyTutorial.Course.Receive);
                    _stage = 1;
                    break;
                case 1:
                    // The course ends with its goal met (the tutorial then starts the match): after the pass has played out.
                    if (_settled < 0f && (_tutorialDone || _tutorial.Running == VolleyTutorial.Course.None)) _settled = _stageClock;
                    if ((_settled >= 0f && _stageClock - _settled > 1.5f) || _stageClock > 150f)
                    {
                        EndTake();
                        _tutorial.Stop(false);
                        _plan = Plan.None;
                        // SPIKE + BLOCK's tutorial: a spike into their court, then a block (AUTO JUMP on: the game skips the
                        // jump practice, there is no ball in it).
                        BeginTake("tutorial: spike and block", new[] { "volleyball_impact", "landing" }, new[] { "volleyball_body_impact" });
                        _tutorialDone = false;
                        _tutorial.Begin(VolleyTutorial.Course.SpikeBlock);
                        _stage = 2;
                    }

                    break;
                case 2:
                    if (_settled < 0f && (_tutorialDone || _tutorial.Running == VolleyTutorial.Course.None)) _settled = _stageClock;
                    if ((_settled >= 0f && _stageClock - _settled > 1.5f) || _stageClock > 150f)
                    {
                        EndTake();
                        _recording = false;
                        HapbeatSceneLog.End(Frame);
                        _audioLog?.Dispose();
                        _audioLog = null;
                        Debug.Log($"[HapticRecord] fired: {string.Join(", ", _fired.Select(p => $"{p.Key}={p.Value}"))}");
                        Debug.Log($"[HapticRecord] game audio: {string.Join(", ", _audioCounts.Select(p => $"{p.Key}={p.Value}"))}");
                        Debug.Log($"[HapticRecord] score you={_rally.PlayerScore} opp={_rally.OpponentScore} returns={_drill.Returns}");
                        Debug.Log($"HAPTIC_RECORD_COMPLETE frames={Frame} events={_events}");
                        Done = true;
                    }

                    break;
            }
        }

        // ------------------------------------------------------------ the game's sounds -> game-audio.jsonl

        /// <summary>
        /// Saved/HapticRecord/game-audio.jsonl (the recording script copies it next to viewer-data.json): every sound the
        /// game starts (GameAudioTap), as the player would hear it without the recording's mute.
        /// </summary>
        private void BeginAudioLog()
        {
            var root = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            var path = Path.Combine(root, "Saved", "HapticRecord", "game-audio.jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            _audioLog = new StreamWriter(path, false, new System.Text.UTF8Encoding(false)) { NewLine = "\n", AutoFlush = true };
            _loops.Clear();
            // A loop started before the recording (the match music) starts at frame 0, at its current position.
            foreach (var source in Object.FindObjectsByType<AudioSource>(FindObjectsSortMode.None))
                if (source.loop && source.isPlaying && source.clip != null) StartLoop(source, GameAudioTap.Kind.Ambient, source.time);
        }

        private void OnAudio(AudioSource source, AudioClip clip, float volumeScale, GameAudioTap.Kind kind)
        {
            if (_audioLog == null || source == null || clip == null) return;
            if (source.loop && clip == source.clip && Mathf.Approximately(volumeScale, 1f))
            {
                StartLoop(source, kind, 0f);
                return;
            }

            var (vol, pan) = Heard(source, volumeScale);
            AudioLine(new[] { ("op", Q("oneshot")), ("clip", Q(ClipPath(clip))), ("vol", N(vol)), ("pitch", N(source.pitch)), ("pan", N(pan)), ("src", Q(source.gameObject.name)) }, kind);
            Count(clip);
        }

        private void StartLoop(AudioSource source, GameAudioTap.Kind kind, float offset)
        {
            var id = $"{source.gameObject.name}#{source.GetInstanceID()}";
            var (vol, pan) = Heard(source, 1f);
            _loops[source] = (id, vol, source.pitch);
            AudioLine(new[] { ("op", Q("loop_start")), ("id", Q(id)), ("clip", Q(ClipPath(source.clip))), ("vol", N(vol)), ("pitch", N(source.pitch)), ("pan", N(pan)), ("offset", N(offset)), ("src", Q(source.gameObject.name)) }, kind);
            Count(source.clip);
        }

        /// <summary>Each frame: a loop that changed its volume or pitch, or stopped.</summary>
        private void TrackLoops()
        {
            if (_audioLog == null || _loops.Count == 0) return;
            foreach (var source in _loops.Keys.ToList())
            {
                var (id, vol0, pitch0) = _loops[source];
                if (source == null || !source.isPlaying)
                {
                    AudioLine(new[] { ("op", Q("loop_stop")), ("id", Q(id)) }, null);
                    _loops.Remove(source);
                    continue;
                }

                var (vol, _) = Heard(source, 1f);
                if (Mathf.Abs(vol - vol0) < 1e-3f && Mathf.Abs(source.pitch - pitch0) < 1e-3f) continue;
                _loops[source] = (id, vol, source.pitch);
                AudioLine(new[] { ("op", Q("loop_set")), ("id", Q(id)), ("vol", N(vol)), ("pitch", N(source.pitch)) }, null);
            }
        }

        /// <summary>
        /// The level at the player's ears (source volume x PlayOneShot scale x the 3D distance roll-off from the listener) and
        /// the pan. The mixer group's level is not included (see the report).
        /// </summary>
        private (float vol, float pan) Heard(AudioSource source, float volumeScale)
        {
            var vol = source.volume * volumeScale;
            var blend = Mathf.Clamp01(source.spatialBlend);
            if (blend <= 0f || _listener == null) return (vol, source.panStereo);
            var listener = _listener.transform;
            var offset = source.transform.position - listener.position;
            var d = offset.magnitude;
            float min = Mathf.Max(1e-3f, source.minDistance), max = Mathf.Max(min, source.maxDistance);
            float att;
            switch (source.rolloffMode)
            {
                case AudioRolloffMode.Linear:
                    att = Mathf.Clamp01((max - d) / Mathf.Max(1e-3f, max - min));
                    break;
                case AudioRolloffMode.Custom:
                    var curve = source.GetCustomCurve(AudioSourceCurveType.CustomRolloff);
                    att = curve != null ? Mathf.Clamp01(curve.Evaluate(Mathf.Clamp01(d / max))) : 1f;
                    break;
                default:
                    att = d <= min ? 1f : min / Mathf.Min(d, max);
                    break;
            }

            var side = d > 1e-4f ? Vector3.Dot(offset / d, listener.right) : 0f;
            return (vol * (1f - blend + blend * att), Mathf.Clamp(side * blend + source.panStereo * (1f - blend), -1f, 1f));
        }

        private static string ClipPath(AudioClip clip)
        {
            var path = AssetDatabase.GetAssetPath(clip);
            // The rally presenter's chimes are made in code (VolleyRallyPresenter.Chime): no file.
            return string.IsNullOrEmpty(path) ? "generated:" + clip.name : path;
        }

        private void Count(AudioClip clip)
        {
            var key = ClipPath(clip);
            _audioCounts[key] = _audioCounts.TryGetValue(key, out var n) ? n + 1 : 1;
        }

        private void AudioLine((string key, string value)[] fields, GameAudioTap.Kind? kind)
        {
            var b = new System.Text.StringBuilder();
            b.Append("{\"t\":").Append(N(Frame / (float)VolleyHapticRecord.Fps)).Append(",\"f\":").Append(Frame);
            foreach (var (key, value) in fields) b.Append(",\"").Append(key).Append("\":").Append(value);
            if (kind == GameAudioTap.Kind.Voice) b.Append(",\"kind\":\"voice\"");
            else if (kind == GameAudioTap.Kind.Ambient) b.Append(",\"kind\":\"ambient\"");
            b.Append('}');
            _audioLog.WriteLine(b.ToString());
        }

        private static string N(float v) => float.IsFinite(v) ? v.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture) : "0";
        private static string Q(string v) => "\"" + (v ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

        public void Abort(string reason)
        {
            if (_recording)
            {
                _recording = false;
                HapbeatSceneLog.End(Frame);
            }

            Failed = Done = true;
        }

        // ------------------------------------------------------------ FixedUpdate: VolleyDrillController.FixedUpdate, tracking forced ready

        public void OnFixed()
        {
            var drill = _drill;
            var aerial = _rally;
            PoseStrikeForStep();
            _l.BeginPhysicsSample();
            _r.BeginPhysicsSample();
            var swing = (Vector3[][])_fSwing.GetValue(drill);
            var swingIndex = ((int)_fSwingIndex.GetValue(drill) + 1) % 8;
            _fSwingIndex.SetValue(drill, swingIndex);
            swing[0][swingIndex] = _l.Ready ? _l.Velocity : Vector3.zero;
            swing[1][swingIndex] = _r.Ready ? _r.Velocity : Vector3.zero;
            if (drill.JoinedHands != null) drill.JoinedHands.Sample(Time.fixedDeltaTime);
            var setHold = SetHold;
            var ball = ActiveBall;
            if (setHold.Holding && (ball == null || !ball.gameObject.activeInHierarchy)) setHold.Cancel();
            if (setHold.Holding)
            {
                _mTickSetHold.Invoke(drill, new object[] { Time.fixedDeltaTime });
                ball = ActiveBall;
                if (ball != null)
                {
                    _fPrev.SetValue(drill, ball.Body.position);
                    _fHave.SetValue(drill, true);
                }
            }
            else if (ball != null && ball.gameObject.activeInHierarchy)
            {
                var current = ball.Body.position;
                var previous = (bool)_fHave.GetValue(drill) ? (Vector3)_fPrev.GetValue(drill) : current;
                var touchLocked = aerial.PlayerTouched;
                if (!touchLocked && Time.time - (float)_fLast.GetValue(drill) >= drill.RehitCooldown)
                    TryTouch(ball, previous, current);
                ball = ActiveBall;
                if (ball != null && !SetHold.Holding)
                {
                    _fPrev.SetValue(drill, ball.Body.position);
                    _fHave.SetValue(drill, true);
                    if (aerial.SampleBall(ball.Body.position, ball.Body.linearVelocity, BallRadius(ball), Time.fixedDeltaTime, ball.Body.linearDamping) && ActiveBall != null)
                        ActiveBall.Body.linearVelocity = aerial.DigVelocity; // a defender dug it: visible pop-up, no floor contact
                }
            }
            else _fHave.SetValue(drill, false); // Never sweep across an unobserved tracking gap.

            _l.EndPhysicsSample();
            _r.EndPhysicsSample();
        }

        private bool Contact(VolleyTrackedHand hand, Vector3 previous, Vector3 current, float reach, out float fraction, out Vector3 normal)
        {
            var args = new object[] { hand, previous, current, reach, 0f, Vector3.zero };
            var hit = (bool)_mContact.Invoke(null, args);
            fraction = (float)args[4];
            normal = (Vector3)args[5];
            return hit;
        }

        private bool ContactBox(BoxCollider box, Vector3 previousPosition, Quaternion previousRotation, Vector3 previous, Vector3 current, float radius, out float fraction, out Vector3 normal)
        {
            var args = new object[] { box, previousPosition, previousRotation, previous, current, radius, 0f, Vector3.zero };
            var hit = (bool)_mContactBox.Invoke(null, args);
            fraction = (float)args[6];
            normal = (Vector3)args[7];
            return hit;
        }

        private BoxCollider Forearm(int side) => (BoxCollider)_mForearm.Invoke(_drill, new object[] { side });

        /// <summary>The contact part of VolleyDrillController.FixedUpdate (same order and rules).</summary>
        private void TryTouch(Ball ball, Vector3 previous, Vector3 current)
        {
            var drill = _drill;
            var aerial = _rally;
            var radius = BallRadius(ball);
            var firstSpikeTouch = aerial.IsPlayerSpike && aerial.AwaitingPlayerTouch;
            var jumpHelped = aerial.Assist.IsOn(VolleyAssist.Skill.Jump);
            var helpReach = drill.AssistedTouch ? drill.AssistTouchReach : 0f;
            var reach = radius + (firstSpikeTouch ? drill.SpikeTouchAssist : 0f) + helpReach;
            var l = Contact(_l, previous, current, reach, out var lt, out var ln);
            var r = Contact(_r, previous, current, reach, out var rt, out var rn);
            if (drill.Drill == VolleyDrill.Spike) l = false;
            var joined = drill.JoinedHands != null && drill.JoinedHands.Joined;
            if (joined)
            {
                l = ContactBox(drill.JoinedHands.Volume, drill.JoinedHands.PreviousPosition, drill.JoinedHands.PreviousRotation, previous, current, radius + helpReach, out lt, out ln);
                r = false; // A joined hit is solved once; never also bounce off the individual hands.
            }

            // Block: the forearms are solid too (the hands come first).
            BoxCollider arm = null;
            if (!l && !r && !joined && (bool)_pForearmsActive.GetValue(drill))
            {
                float flt = 0f, frt = 0f;
                Vector3 fln = Vector3.up, frn = Vector3.up;
                var fl = _l.Ready && Forearm(0) != null && ContactBox(Forearm(0), _l.PreviousPhysicsPosition, _l.PreviousPhysicsRotation, previous, current, reach, out flt, out fln);
                var fr = _r.Ready && Forearm(1) != null && ContactBox(Forearm(1), _r.PreviousPhysicsPosition, _r.PreviousPhysicsRotation, previous, current, reach, out frt, out frn);
                if (fl && (!fr || flt <= frt)) { l = true; lt = flt; ln = fln; arm = Forearm(0); }
                else if (fr) { r = true; rt = frt; rn = frn; arm = Forearm(1); }
            }

            if (l || r)
            {
                var hand = l && (!r || lt <= rt) ? _l : _r;
                var normal = hand == _l ? ln : rn;
                var touch = aerial.CurrentPlayerTouch;
                if (!joined && aerial.HoldsSet)
                {
                    _mBeginSetHold.Invoke(drill, new object[] { hand });
                    Note(touch, "set catch");
                    return;
                }

                var incoming = ball.Body.linearVelocity;
                var handVelocity = joined ? drill.JoinedHands.Velocity : hand.Velocity;
                var swing = handVelocity;
                if (!joined)
                {
                    var fastest = (Vector3)_mSwingVelocity.Invoke(drill, new object[] { hand == _l ? 0 : 1 });
                    swing = handVelocity.sqrMagnitude > .25f ? handVelocity.normalized * Mathf.Max(handVelocity.magnitude, fastest.magnitude) : fastest;
                }

                var spikeSwing = firstSpikeTouch && swing.magnitude >= (jumpHelped ? drill.AssistSpikeSwingSpeed : drill.SpikeSwingSpeed);
                var velocity = spikeSwing
                    ? aerial.SpikeShot(ball.Body.position, swing, aerial.SpikeSpeed(ball.Body.position, swing.magnitude))
                    : drill.ReturnForBall(ball.Feel, incoming, handVelocity, normal);
                var point = Vector3.Lerp(previous, current, hand == _l ? lt : rt);
                var zone = joined || arm != null ? 0f : VolleyDrillController.HandZone(hand, point);
                var zoned = touch == VolleyAerialSequence.PlayerTouch.Spike || touch == VolleyAerialSequence.PlayerTouch.Block;
                var tip = touch == VolleyAerialSequence.PlayerTouch.Spike && zone >= drill.SpikeFingertipZone;
                if (tip) aerial.ShowTouchFlash(point);
                if (tip) velocity *= drill.FingertipSpikeScale;
                else if (touch == VolleyAerialSequence.PlayerTouch.Block) velocity = aerial.BlockShot(ball.Body.position, velocity);
                if (aerial.OverrideTouchVelocity(handVelocity, ball.Body.position, velocity, normal.y > 0f, out var modelled)) velocity = modelled; // serve / set / pass
                if (!ball.Deflect(velocity)) return;

                ball.Body.linearDamping = drill.ResponseFor(ball.Feel)?.ReturnDrag ?? 0f;
                var volume = joined ? drill.JoinedHands.Volume : arm != null ? arm : hand.ContactVolume;
                var localHit = volume.transform.InverseTransformPoint(Vector3.Lerp(previous, current, hand == _l ? lt : rt)) - volume.center;
                var half = volume.size * .5f;
                for (var axis = 0; axis < 3; axis++) localHit[axis] = Mathf.Clamp(localHit[axis], -half[axis], half[axis]);
                var localNormal = volume.transform.InverseTransformDirection(normal);
                for (var axis = 0; axis < 3; axis++)
                    if (Mathf.Abs(localNormal[axis]) > .5f) localHit[axis] = Mathf.Sign(localNormal[axis]) * half[axis];
                ball.Body.position = volume.transform.TransformPoint(volume.center + localHit) + normal * (radius + .01f);
                var impulse = (velocity - incoming).magnitude;
                var receive = touch == VolleyAerialSequence.PlayerTouch.Receive;
                var gain = drill.FixedTouchGains && zoned ? drill.SpikeBlockHapticGain : drill.FixedTouchGains && receive ? drill.ReceiveHapticGain : drill.ImpactGain(impulse);
                if (receive && !drill.FixedTouchGains) gain = Mathf.Max(gain, drill.ReceiveMinimumGain);
                var bothArms = joined || receive && Vector3.Distance(_l.transform.position, _r.transform.position) <= drill.ReceiveBothArmsDistance;
                _mReport.Invoke(drill, new object[] { ball, hand, bothArms, gain });
                _fLast.SetValue(drill, Time.time);
                _pReturns.SetValue(drill, drill.Returns + 1);
                aerial.RegisterPlayerTouch();
                if (zoned) aerial.NoteTouchZone(zone, tip, touch == VolleyAerialSequence.PlayerTouch.Spike);
                Note(touch, $"{(hand == _l ? "L" : "R")} in={incoming.magnitude:0.0} out={velocity.magnitude:0.0} vin={incoming.ToString("F1")} vout={velocity.ToString("F1")} n={normal.ToString("F2")} zone={zone:0.00} tip={tip} both={bothArms} local={hand.transform.InverseTransformPoint(point).ToString("F3")}");
            }
            else if (aerial.AwaitingPlayerTouch)
            {
                foreach (var hand in new[] { _l, _r })
                    if (Vector3.Distance(hand.transform.position, current) < drill.NearHandDistance)
                        aerial.NoteHandNearBall(hand.Ready && hand.ContactVolume != null && hand.ContactVolume.enabled);
            }
        }

        private void Note(VolleyAerialSequence.PlayerTouch touch, string detail)
        {
            detail += $" headToL={HeadDistance(_l):0.00} headToR={HeadDistance(_r):0.00} cam={_cam.transform.position:F2}";
            _touches[touch] = Touches(touch) + 1;
            Debug.Log($"[HapticRecord] frame {Frame} touch {touch} {detail}");
        }

        /// <summary>Horizontal distance (m) from the eye to the hand's wrist.</summary>
        private float HeadDistance(VolleyTrackedHand hand)
        {
            var d = hand.transform.position - _cam.transform.position;
            d.y = 0f;
            return d.magnitude;
        }

        // ------------------------------------------------------------ Update: the rally part of VolleyDrillController.Update

        public void OnUpdate()
        {
            if (Hapbeat.DemoSwitch.DemoPause.IsPaused) Hapbeat.DemoSwitch.DemoPause.Resume();
            GameInputGate.SetBlocked(false);
            // Silent: the listener at volume 0, the editor's master mute, and every source muted, including the ones the game
            // adds while it plays. The listener is not paused: the game's music only starts with an unpaused listener.
            AudioListener.volume = 0f;
            foreach (var s in Object.FindObjectsByType<AudioSource>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                s.mute = true;
            var dt = Time.deltaTime;
            _simTime += dt;
            _timeOffset = Time.time - _simTime;
            _mUpdateForearms.Invoke(_drill, null);
            var ball = ActiveBall;
            if (ball != null)
            {
                var age = (float)_fAge.GetValue(_drill) + dt;
                _fAge.SetValue(_drill, age);
                if (ball.State == BallState.Idle || ball.State == BallState.Dead)
                {
                    _rally.RegisterBallUnavailable();
                    _fBall.SetValue(_drill, null);
                }
                else if (age > _drill.MaximumBallAge)
                {
                    ball.Kill("volley timeout");
                    _rally.RegisterBallUnavailable();
                    _fBall.SetValue(_drill, null);
                }
            }

            _stable += dt;
            if (!_drill.HoldRally && _stable >= _drill.ReadySeconds && _rally.TickRally(dt, ActiveBall != null, out var start, out var destination, out var flight))
            {
                _mLaunch.Invoke(_drill, new object[] { start, destination, flight });
                OnLaunch(destination, flight);
            }

            Script(dt);
        }

        private void OnLaunch(Vector3 destination, float flight)
        {
            var touch = _rally.CurrentPlayerTouch;
            Debug.Log($"[HapticRecord] frame {Frame} launch phase={_rally.Phase} awaited={touch} s={flight:0.00} dest={destination:F2} head={_drill.Head.position:F2} cam={_cam.transform.position:F2} grounded={_rally.GroundedEye:F2}");
            switch (touch)
            {
                case VolleyAerialSequence.PlayerTouch.Spike:
                    _plan = Plan.Spike;
                    _aimChosen = false;
                    _planVelocity = Vector3.down * 6f;
                    break;
                case VolleyAerialSequence.PlayerTouch.Block:
                    _plan = Plan.Block;
                    break;
                case VolleyAerialSequence.PlayerTouch.Serve:
                    _plan = Plan.Serve;
                    _aimChosen = true;
                    _swingDir = (F * .944f + Vector3.up * .33f).normalized;
                    break;
                case VolleyAerialSequence.PlayerTouch.Receive:
                    _plan = Plan.Receive;
                    // The game aims at chest height; the platform takes the ball a little lower on its way down (waist to chest).
                    _receiveHeight = Mathf.Min(destination.y, _rally.GroundedEye.y - ReceiveDrop);
                    _descentFound = false;
                    break;
                default:
                    return;
            }

            _planContact = _simTime + flight;
            _planPoint = destination;
        }

        // ------------------------------------------------------------ the scripted head and hands (before LateUpdate: the ghost hands follow)

        private static float Smooth(float a, float b, float x) => Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(a, b, x));

        private static Quaternion HandRot(Vector3 fingers, Vector3 dorsal)
        {
            // XR Hands joint frame: +Z toward the fingertips, +Y out of the back of the hand.
            fingers.Normalize();
            dorsal = Vector3.ProjectOnPlane(dorsal, fingers).normalized;
            return Quaternion.LookRotation(fingers, dorsal);
        }

        /// <summary>Wrist pose that puts this hand's contact-box centre at <paramref name="centre"/> with rotation <paramref name="rot"/>.</summary>
        private static Pose BoxAt(VolleyTrackedHand hand, Vector3 centre, Quaternion rot)
        {
            var box = hand.ContactVolume;
            if (box == null) return new Pose(centre, rot);
            var local = Quaternion.Inverse(hand.transform.rotation) * (box.transform.TransformPoint(box.center) - hand.transform.position);
            return new Pose(centre - rot * local, rot);
        }

        /// <summary>The pose pulled back to <see cref="MaxReach"/> from the eye on the floor plane (the height is kept).</summary>
        private static Pose WithinReach(Pose p, Vector3 eye)
        {
            var flat = Vector3.ProjectOnPlane(p.position - eye, Vector3.up);
            if (flat.magnitude <= MaxReach) return p;
            return new Pose(p.position - flat + flat.normalized * MaxReach, p.rotation);
        }

        private static Pose Blend(Pose a, Pose b, float t) => new Pose(Vector3.Lerp(a.position, b.position, t), Quaternion.Slerp(a.rotation, b.rotation, t));

        /// <summary>
        /// The ready stance: hands in front of the chest, fingers up, the backs of the hands toward the eye (palms toward the
        /// net), so the video shows the back of the hand, not open palms seen through the wrist.
        /// </summary>
        private Pose Ready(bool left, Vector3 eye)
        {
            var s = left ? -1f : 1f;
            var p = eye + F * .34f + Rt * (.19f * s) - Vector3.up * .40f;
            return new Pose(p, HandRot(Vector3.up * .9f + F * .3f - Rt * (.1f * s), -F * .9f + Vector3.up * .2f + Rt * (.25f * s)));
        }

        private Pose Raised(bool left, Vector3 eye)
        {
            var s = left ? -1f : 1f;
            var p = eye + F * .18f + Rt * (.30f * s) + Vector3.up * .42f;
            return new Pose(p, HandRot(Vector3.up * .9f + F * .25f + Rt * (.12f * s), -F + Vector3.up * .1f));
        }

        /// <summary>
        /// The spike / serve: the right hand raised with the jump, cocked above the right ear, struck through the ball along
        /// the chosen direction, followed through; the left hand tucked. <paramref name="predict"/>: in a physics step, where
        /// the ball's state is that step's, the contact point is predicted from it (in a frame the ball is up to a step old).
        /// </summary>
        private void Strike(float now, Vector3 eye, bool predict, ref Pose left, ref Pose right)
        {
            var serve = _plan == Plan.Serve;
            var tc = _planContact + (serve ? ServeDelay : SpikeDelay);
            var speed = serve ? ServeSwingSpeed : SwingSpeed;
            if (predict) PredictBall(now, tc);

            if (!_aimChosen && now > tc - .3f)
            {
                _swingDir = ChooseSpikeDirection(_planPoint);
                _aimChosen = true;
            }

            var dir = _aimChosen ? _swingDir : (F * .9f - Vector3.up * .42f).normalized;
            var cocked = new Pose(eye + Rt * .27f + Vector3.up * .36f - F * .04f, HandRot(Vector3.up * .8f - F * .45f + Rt * .1f, -F * .8f - Vector3.up * .5f));
            // The contact box's centre (the palm) runs through the predicted ball point at the contact time, the palm facing
            // the ball as it comes at the moving hand (against the ball's velocity relative to the hand). With the palm along
            // the swing, the falling ball came at the hand from above and first met the (assist-widened) box past the
            // fingertips: a tip. The shot follows the swing, not the palm (SpikeShot). The box sits 7 cm up the fingers from
            // the ball, so the ball meets the lower palm with room for a step's timing either way (a tip is past 85 %).
            var toward = _planVelocity - dir * speed;
            var palmBack = toward.sqrMagnitude > 1e-4f ? toward.normalized : -dir;
            var strikeFingers = Vector3.ProjectOnPlane(Vector3.up, palmBack).normalized;
            var line = BoxAt(_r, _planPoint + strikeFingers * .07f + dir * speed * (now - tc), HandRot(strikeFingers, palmBack));
            var follow = new Pose(eye + F * .48f + Rt * .10f - Vector3.up * .20f, HandRot(F * .8f - Vector3.up * .55f, Vector3.up * .7f - F * .2f + Rt * .3f));
            var up = Smooth(tc - .95f, tc - .55f, now);
            right = Blend(right, Raised(false, eye), up);
            right = Blend(right, cocked, Smooth(tc - .5f, tc - .22f, now));
            right = Blend(right, line, Smooth(tc - .2f, tc - .09f, now));
            right = Blend(right, follow, Smooth(tc + .03f, tc + .25f, now));
            var tuck = new Pose(eye + F * .30f - Rt * .26f - Vector3.up * .32f, HandRot(F * .7f + Vector3.up * .3f + Rt * .3f, -Rt * .6f + Vector3.up * .6f));
            left = Blend(left, Raised(true, eye), up);
            left = Blend(left, tuck, Smooth(tc - .45f, tc - .15f, now));
            left = Blend(left, Ready(true, eye), Smooth(tc + .5f, tc + 1.0f, now));
            right = Blend(right, Ready(false, eye), Smooth(tc + .9f, tc + 1.4f, now));
        }

        /// <summary>
        /// Before each physics step's contact test: the strike posed at that step's time. The contact test sweeps the hand
        /// from the last step's pose to this one, 50 times a second; posed only per rendered frame (30 Hz), the hand jumped
        /// 0.23 m between tests at the swing speed and the ball met it near the fingertips (counted as a tip).
        /// </summary>
        private void PoseStrikeForStep()
        {
            if (_plan != Plan.Spike && _plan != Plan.Serve)
            {
                _haveFixedPose = false;
                return;
            }

            var now = Time.fixedTime - _timeOffset;
            var eye = _cam.transform.position;
            Pose left = Ready(true, eye), right = Ready(false, eye);
            Strike(now, eye, true, ref left, ref right);
            left = WithinReach(left, eye);
            right = WithinReach(right, eye);
            var dt = Time.fixedDeltaTime;
            if (_haveFixedPose)
            {
                SetAuto(_l, "Velocity", Vector3.ClampMagnitude((left.position - _fixedL) / dt, _l.MaximumHandSpeed));
                SetAuto(_r, "Velocity", Vector3.ClampMagnitude((right.position - _fixedR) / dt, _r.MaximumHandSpeed));
            }

            _fixedL = left.position;
            _fixedR = right.position;
            _haveFixedPose = true;
            _l.transform.SetPositionAndRotation(left.position, left.rotation);
            _r.transform.SetPositionAndRotation(right.position, right.rotation);
        }

        public void OnPreLate()
        {
            var now = _simTime;
            var fps = VolleyHapticRecord.Fps;
            // Strikes: the head leans left so the ball meets the right hand in front of the right shoulder (as a real hitter does).
            var leanTarget = 0f;
            if (_plan == Plan.Spike || _plan == Plan.Serve)
                leanTarget = now > _planContact - 1.1f && now < _planContact + .6f ? -Lean : 0f;
            _headLean = Mathf.MoveTowards(_headLean, leanTarget, (1f / fps) * .5f);
            var leanLocal = _cam.transform.parent.InverseTransformDirection(Rt) * _headLean;
            var stanceLocal = new Vector3(0, HeadHeight, 0) + leanLocal;
            // The body steps under the ball: the receive platform and the block hands stay in front of the eye at an arm's
            // reach, instead of the hands going out to where the ball is (hands a metre or more away, without a body).
            // Only points fixed in the world (the ball's descent, the block's planned point) are stepped to; the game's
            // expected block point follows the eye and would never be reached.
            var stanceEye = _cam.transform.parent.TransformPoint(stanceLocal);
            var stepTarget = Vector3.zero;
            if (_plan == Plan.Receive) stepTarget = _descentFound ? Vector3.ProjectOnPlane(_planPoint - stanceEye, Vector3.up) - F * ReceiveReach : _step;
            else if (_plan == Plan.Block) stepTarget = Vector3.ProjectOnPlane(_planPoint - stanceEye, Vector3.up) - F * BlockReach;
            stepTarget = Vector3.ClampMagnitude(stepTarget, MaxStep);
            // The block's spike arrives about 0.2 s after it is announced: the head pulls back quickly (as a blocker's does).
            var block = _plan == Plan.Block;
            _step = Vector3.SmoothDamp(_step, stepTarget, ref _stepVel, block ? BlockStepTime : StepTime, block ? BlockStepSpeed : StepSpeed, 1f / fps);
            _cam.transform.localPosition = stanceLocal + _cam.transform.parent.InverseTransformDirection(_step);
            var eye = _cam.transform.position;

            Pose left = Ready(true, eye), right = Ready(false, eye);
            var airborne = _rally.Jump != null && _rally.Jump.Airborne;

            if (_plan == Plan.Spike || _plan == Plan.Serve)
            {
                // The physics steps posed the strike (OnFixed); the frame draws the same swing at its own time.
                Strike(now, eye, false, ref left, ref right);
                if (now > _planContact + 1.5f) _plan = Plan.None;
            }
            else if (_plan == Plan.Receive)
            {
                // Forearm platform (joined hands) in front of the waist, wrists together, platform facing up toward the net, the
                // backs of the hands up toward the eye. The game aims the serve at the forearms (LaunchToForearms), but the ball
                // leaves the server later than the launch is announced, so the platform waits where the ball will come down
                // through that height (predicted from its flight), at that time. (Meeting the ball at the announced time put the
                // hands high in the air in front of the eye, like hands floating without a body.)
                PredictDescent(now);
                var tc = _planContact;
                // The platform tilted 35 degrees toward the net (the game's joined-hands surface is normal to the fingers): the
                // serve comes in flat toward the player, and a flatter platform (15 degrees) sent it straight up or back.
                var fingers = (F * .819f - Vector3.up * .574f).normalized;
                var n = Vector3.ProjectOnPlane(Vector3.up, fingers).normalized;
                // The platform lifts through the ball after the touch (a lift before it carried the platform over the ball).
                var lift = n * 2f * Mathf.Clamp(now - tc, 0f, .2f);
                var pl = new Pose(_planPoint - Rt * .07f + lift - fingers * .04f, HandRot(fingers + Rt * .1f, n));
                var pr = new Pose(_planPoint + Rt * .07f + lift - fingers * .04f, HandRot(fingers - Rt * .1f, n));
                var w = Smooth(tc - .7f, tc - .3f, now) * (1f - Smooth(tc + .4f, tc + .9f, now));
                left = Blend(left, pl, w);
                right = Blend(right, pr, w);
                if (now > tc + 1f) _plan = Plan.None;
            }
            else if (_plan == Plan.Block || _rally.Phase == VolleyAerialSequence.RallyPhase.OpponentSet
                     || _rally.Phase == VolleyAerialSequence.RallyPhase.OpponentReceive
                     || (_rally.Mode == VolleyAerialSequence.RallyMode.Match && _rally.RoleTouch == VolleyAerialSequence.PlayerTouch.Block && airborne))
            {
                var point = _plan == Plan.Block ? _planPoint : ExpectedBlockPoint();
                // Until the spike is announced, the raised hands wait an arm's reach out (the expected point is just in front
                // of the eye, where the forearms hang down across the view); then the head pulls back from the planned point.
                if (_plan != Plan.Block) point += F * Mathf.Max(0f, BlockReach - Vector3.Dot(point - eye, F));
                var tc = _plan == Plan.Block ? _planContact : now + 10f;
                // Fingers tilted 20 degrees forward: the forearm (along the wrist's back axis) points down toward the shoulder,
                // so it comes up into the view from below as a real arm does. (Tilted 40 degrees, the forearm ran back past
                // the eye and crossed the view from the upper corner.)
                var tilt = 20f * Mathf.Deg2Rad;
                var palm = F * Mathf.Cos(tilt) - Vector3.up * Mathf.Sin(tilt);
                var fingers = Vector3.up * Mathf.Cos(tilt) + F * Mathf.Sin(tilt);
                var press = F * Mathf.Clamp(now - (tc - .12f), 0f, .25f) * 1.2f;
                // The fingers lean in a little, so the forearms (drawn by the game during a block) run out toward the shoulders.
                var bl = BoxAt(_l, point - Rt * .115f + press, HandRot(fingers + Rt * .12f, -palm));
                var br = BoxAt(_r, point + Rt * .115f + press, HandRot(fingers - Rt * .12f, -palm));
                // Arms go up with the jump, held through the contact, come down on landing.
                var target = airborne || (_plan == Plan.Block && now < tc + .3f) ? 1f : 0f;
                if (_rally.Phase == VolleyAerialSequence.RallyPhase.OpponentReceive) target = 0f;
                _blockBlend = Mathf.MoveTowards(_blockBlend, target, Time.deltaTime / (target > _blockBlend ? .28f : .45f));
                var w = Mathf.SmoothStep(0f, 1f, _blockBlend);
                // Half-raised guard while the opponent sets.
                if (_rally.Phase == VolleyAerialSequence.RallyPhase.OpponentSet || _rally.Phase == VolleyAerialSequence.RallyPhase.OpponentReceive)
                {
                    left = Blend(left, Raised(true, eye), .35f);
                    right = Blend(right, Raised(false, eye), .35f);
                }

                left = Blend(left, bl, w);
                right = Blend(right, br, w);
                if (_plan == Plan.Block && now > tc + 1.2f) _plan = Plan.None;
            }

            left = WithinReach(left, eye);
            right = WithinReach(right, eye);

            // Velocity from the actual motion (includes the jump's lift), like tracked hands.
            var fdt = Mathf.Max(1e-4f, Time.deltaTime);
            if (_havePrevPose)
            {
                SetAuto(_l, "Velocity", Vector3.ClampMagnitude((left.position - _prevL.position) / fdt, _l.MaximumHandSpeed));
                SetAuto(_r, "Velocity", Vector3.ClampMagnitude((right.position - _prevR.position) / fdt, _r.MaximumHandSpeed));
            }

            _prevL = left;
            _prevR = right;
            _havePrevPose = true;
            _l.transform.SetPositionAndRotation(left.position, left.rotation);
            _r.transform.SetPositionAndRotation(right.position, right.rotation);
            SetAuto(_l, "Ready", true);
            SetAuto(_r, "Ready", true);
            if (_l.Visual != null && !_l.Visual.gameObject.activeSelf) _l.Visual.gameObject.SetActive(true);
            if (_r.Visual != null && !_r.Visual.gameObject.activeSelf) _r.Visual.gameObject.SetActive(true);

            // Head: follow the ball with natural lag, but keep the court in the frame (a promo, not a sky view).
            var court = NetCentre + F * 4.5f + Vector3.up * 1.5f;
            var look = court;
            var vb = VisibleBall;
            float tau = .25f, courtWeight = 0f, maxPitch = PitchMax, minPitch = -24f;
            var ph = _rally.Phase;
            var blockWindow = ph == VolleyAerialSequence.RallyPhase.OpponentSet || (ph == VolleyAerialSequence.RallyPhase.OpponentSpike && !_rally.PlayerTouched);
            if (blockWindow)
            {
                // Read the attacker over the net; as the jump rises, the raised hands come into the top of the view (the eye stays
                // on the attacker, so the hands and the forearms behind them do not fill the frame).
                var release = _rally.Opponent != null && _rally.Opponent.gameObject.activeInHierarchy ? _rally.Opponent.ReleasePosition : court;
                var bpnt = _plan == Plan.Block ? _planPoint : ExpectedBlockPoint();
                look = Vector3.Lerp(release, bpnt, airborne ? .35f : .2f);
                tau = .2f;
                maxPitch = BlockPitchMax;
            }
            else if (vb != null)
            {
                var bp = vb.transform.position;
                look = bp;
                if (ph == VolleyAerialSequence.RallyPhase.AllyReceive || ph == VolleyAerialSequence.RallyPhase.OpponentReceive) courtWeight = .45f;
                else if (ph == VolleyAerialSequence.RallyPhase.PlayerSpike && !_rally.PlayerTouched) { courtWeight = .12f; maxPitch = 38f; }
                else if (_rally.PlayerTouched && (ph == VolleyAerialSequence.RallyPhase.PlayerSpike || ph == VolleyAerialSequence.RallyPhase.OpponentSpike))
                {
                    tau = .13f;
                    minPitch = -38f;
                    // After a block the eye does not chase the rebound up past the raised hands (their forearms would fill the view).
                    if (ph == VolleyAerialSequence.RallyPhase.OpponentSpike) maxPitch = BlockPitchMax;
                }
                else if (ph == VolleyAerialSequence.RallyPhase.PlayerServe && !_rally.PlayerTouched) courtWeight = .45f;
                else if (ph == VolleyAerialSequence.RallyPhase.PlayerReceive && !_rally.PlayerTouched)
                {
                    // Follow the serve down to the platform in front of the waist, so the forearms are in view at the touch.
                    look = Vector3.Lerp(bp, _planPoint, Smooth(_planContact - .7f, _planContact - .2f, _simTime));
                    minPitch = -55f;
                    tau = .18f;
                }
            }

            var want = (look - _cam.transform.position).normalized;
            if (courtWeight > 0f) want = Vector3.Slerp(want, (court - _cam.transform.position).normalized, courtWeight);
            var pitch = Mathf.Clamp(Mathf.Asin(Mathf.Clamp(want.y, -1f, 1f)) * Mathf.Rad2Deg, minPitch, maxPitch);
            var flat = Vector3.ProjectOnPlane(want, Vector3.up).normalized;
            if (flat.sqrMagnitude < .01f) flat = F;
            var yaw = Mathf.Clamp(Vector3.SignedAngle(F, flat, Vector3.up), -50f, 50f);
            want = Quaternion.AngleAxis(yaw, Vector3.up) * Quaternion.AngleAxis(-pitch, Rt) * F;
            if (!_haveLook)
            {
                _lookDir = want;
                _haveLook = true;
            }

            _lookDir = Vector3.Slerp(_lookDir, want, 1f - Mathf.Exp(-(1f / fps) / tau)).normalized;
            _cam.transform.rotation = Quaternion.LookRotation(_lookDir, Vector3.up);
        }

        /// <summary>The ball (point and velocity) at the contact time <paramref name="tc"/>, with the same integrator as PhysX (semi-implicit Euler).</summary>
        private void PredictBall(float now, float tc)
        {
            var ball = VisibleBall;
            if (ball == null || ball != ActiveBall || now >= tc - .02f || _rally.PlayerTouched) return;
            Vector3 p = ball.Body.position, v = ball.Body.linearVelocity;
            var dt = Time.fixedDeltaTime;
            for (var t = now; t < tc - dt * .5f; t += dt)
            {
                v += Physics.gravity * dt;
                p += v * dt;
            }

            _planPoint = p;
            _planVelocity = v;
        }

        /// <summary>
        /// Receive: when and where the ball, falling, passes the height the game aimed it at (<see cref="_receiveHeight"/>),
        /// with the same integrator as PhysX; sets the plan's contact time and point.
        /// </summary>
        private void PredictDescent(float now)
        {
            var ball = ActiveBall;
            if (ball == null || _rally.PlayerTouched || _descentFound && now > _planContact - .05f) return;
            Vector3 p = ball.Body.position, v = ball.Body.linearVelocity;
            if (v.magnitude < 2f)
            {
                // Still in the server's hands (or not yet moving): the platform stays down until the serve is in the air.
                if (!_descentFound) _planContact = Mathf.Max(_planContact, now + .8f);
                return;
            }

            var dt = Time.fixedDeltaTime;
            for (var t = 0f; t < 4f; t += dt)
            {
                if (v.y < 0f && p.y <= _receiveHeight)
                {
                    _planContact = now + t;
                    _planPoint = p;
                    _descentFound = true;
                    return;
                }

                v += Physics.gravity * dt;
                p += v * dt;
            }
        }

        private Vector3 ExpectedBlockPoint()
        {
            var eye = _rally.GroundedEye;
            var lateral = 0f;
            if (_rally.Opponent != null)
            {
                var release = _rally.Opponent.ReleasePosition;
                var direction = Quaternion.AngleAxis(_rally.AttackYaw, Vector3.up) * -F;
                var along = Vector3.Dot(release - (eye + F * _drill.ContactForwardDistance), F);
                lateral = Vector3.Dot(release - eye, Rt) + Vector3.Dot(direction, Rt) / Mathf.Max(.2f, Vector3.Dot(direction, -F)) * along;
                lateral = Mathf.Clamp(lateral, -_rally.BlockLateralLimit, _rally.BlockLateralLimit);
            }

            var p = eye + F * _drill.ContactForwardDistance + Rt * lateral;
            p.y = eye.y + _rally.BlockJumpHeight + _rally.BlockReachAboveEye;
            return p;
        }

        /// <summary>
        /// Downward spike aimed at the widest gap in the block, kept inside the opponent court. The gap is measured where the
        /// ball passes their blockers (BlockerNetDistance past the net; measured at the net, the half-metre from the contact
        /// moved the ball too little sideways and every aim went straight into the middle blocker), within the game's
        /// largest spike yaw (SpikeMaximumYaw).
        /// </summary>
        private Vector3 ChooseSpikeDirection(Vector3 contact)
        {
            var net = NetCentre;
            var dNet = Mathf.Max(.3f, Vector3.Dot(net - contact, F));
            var dBlock = dNet + _rally.BlockerNetDistance;
            var contactLat = Vector3.Dot(contact - net, Rt);
            var blockLat = new List<float>();
            if (_rally.Blockers != null)
                for (var i = 0; i < _rally.Blockers.Length; i++)
                    // Every blocker on court, not only the ones already jumping: they jump after the aim is chosen.
                    if (_rally.Blockers[i] != null && _rally.Blockers[i].gameObject.activeInHierarchy)
                        blockLat.Add(Vector3.Dot(_rally.Blockers[i].transform.position - net, Rt));
            float bestAngle = 0f, bestScore = float.NegativeInfinity;
            var maxYaw = _rally.SpikeMaximumYaw - 1f;
            for (var a = -maxYaw; a <= maxYaw; a += 1f)
            {
                var tan = Mathf.Tan(a * Mathf.Deg2Rad);
                float cross = contactLat + tan * dBlock, land = contactLat + tan * (dNet + 5f);
                if (Mathf.Abs(land) > 3.8f) continue;
                var gap = blockLat.Count == 0 ? 3f : blockLat.Min(b => Mathf.Abs(b - cross));
                var score = Mathf.Min(gap, 1.0f) * 3f - Mathf.Abs(a) * .01f;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestAngle = a;
                }
            }

            Debug.Log($"[HapticRecord] frame {Frame} spike aim {bestAngle:0} deg (contact side {contactLat:0.00} m, blockers at {string.Join(" / ", blockLat.Select(b => b.ToString("0.00")))} m)");
            var horiz = Quaternion.AngleAxis(bestAngle, Vector3.up) * F;
            return (horiz * Mathf.Sqrt(1f - SpikeDrop * SpikeDrop) - Vector3.up * SpikeDrop).normalized;
        }

        // ------------------------------------------------------------ the recorder (end of PostLateUpdate: the frame is final)

        public void OnRender()
        {
            if (!_recording) return;
            _cam.fieldOfView = Fov;
            _cam.aspect = VolleyHapticRecord.Width / (float)VolleyHapticRecord.Height;
            var request = new UniversalRenderPipeline.SingleCameraRequest { destination = _target };
            RenderPipeline.SubmitRenderRequest(_cam, request);
            var previous = RenderTexture.active;
            RenderTexture.active = _target;
            _read.ReadPixels(new Rect(0, 0, VolleyHapticRecord.Width, VolleyHapticRecord.Height), 0, 0, false);
            _read.Apply(false);
            RenderTexture.active = previous;
            var bytes = _read.GetRawTextureData<byte>().ToArray();
            var path = Path.Combine(_frames, $"f{Frame:00000}.png");
            while (_writes.Count(t => !t.IsCompleted) > 12) System.Threading.Thread.Sleep(5);
            _writes.Add(Task.Run(() => File.WriteAllBytes(path, ImageConversion.EncodeArrayToPNG(bytes, GraphicsFormat.R8G8B8_UNorm, VolleyHapticRecord.Width, VolleyHapticRecord.Height))));
            TrackLoops();
            Frame++;
        }

        public void Close()
        {
            if (_relay != null) _relay.EventReported -= OnHaptic;
            GameAudioTap.Started -= OnAudio;
            _audioLog?.Dispose();
            _audioLog = null;
            if (_target != null)
            {
                _target.Release();
                Object.DestroyImmediate(_target);
            }

            if (_read != null) Object.DestroyImmediate(_read);
        }
    }
}
