using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.UI;
using XLua;
using ETMR.AppSDK;

namespace DoomEtmr.Runtime
{
    /// <summary>
    /// Play-mode replacement for the ETMR platform.
    ///
    /// The real shell supplies a LuaEnv and a global EMRAPI table, then
    /// instantiates the app's entry prefab. This host does the same on a bare
    /// scene so the game can be driven from the editor instead of being packaged,
    /// copied to the phone and installed for every change.
    ///
    /// Only the parts of EMRAPI that doom.lua actually calls are implemented.
    /// Everything else is deliberately absent: a missing member shows up as a
    /// clear error here rather than silently working in the editor and failing on
    /// the device.
    /// </summary>
    [DefaultExecutionOrder(-10000)]     // the host must exist before LuaBehaviour starts
    public sealed class DoomTestHost : MonoBehaviour, IEtmrHost
    {
        [Header("App content (assigned by Doom/Setup Test Scene)")]
        [Tooltip("Entry prefab of the app: the window with the RawImage and LuaBehaviour.")]
        public GameObject windowPrefab;

        [Tooltip("The 3D world: level, player and camera. Loaded from Lua via EMRAPI.Bundle.")]
        public GameObject worldPrefab;

        [Tooltip("The second world the level menu can start, when the app ships one.")]
        public GameObject testWorldPrefab;

        [Header("Window")]
        [Tooltip("Size of the simulated app window, matching app.json.")]
        public int windowWidth = 640;
        public int windowHeight = 400;

        [Header("Debug")]
        public bool showHud = true;
        [Tooltip("Slow the simulation down to inspect movement and doors.")]
        [Range(0.1f, 2f)]
        public float timeScale = 1f;

        private LuaEnv _env;
        private DoomEmrApi _api;
        private GameObject _windowInstance;

        // Reported by Lua through EMRAPI.Debug, drawn in the overlay.
        private readonly Dictionary<string, string> _luaValues = new Dictionary<string, string>();
        private readonly List<string> _luaOrder = new List<string>();

        private Transform _player;
        private CharacterController _controller;
        private Vector3 _spawnLocalPos;
        private Quaternion _spawnLocalRot;

        private float _fpsSmoothed;

        public LuaEnv Env { get { return _env; } }
        public bool IsReady { get { return _env != null; } }

        // ------------------------------------------------------------ lifecycle

        private void Awake()
        {
            _env = new LuaEnv();
            _api = new DoomEmrApi(this);
            _env.Global.Set("EMRAPI", _api);

            EtmrHost.Register(this);
            EtmrHost.NotifyReady();
        }

        private void Start()
        {
            if (windowPrefab == null)
            {
                Debug.LogError("[DoomTestHost] windowPrefab not assigned. " +
                               "Run Doom/Setup Test Scene.");
                return;
            }

            BuildWindow();
        }

        /// <summary>
        /// Recreates what window mode does on the device: a canvas holding a
        /// fixed-aspect panel that the entry prefab stretches into.
        /// </summary>
        private void BuildWindow()
        {
            var canvasGo = new GameObject("TestCanvas",
                typeof(Canvas), typeof(CanvasScaler), typeof(GraphicRaycaster));
            var canvas = canvasGo.GetComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;

            var scaler = canvasGo.GetComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(windowWidth, windowHeight);
            // Match height so the render target keeps its aspect on any game view.
            scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
            scaler.matchWidthOrHeight = 1f;

            var frame = new GameObject("WindowFrame", typeof(RectTransform));
            frame.transform.SetParent(canvasGo.transform, false);
            var frameRect = frame.GetComponent<RectTransform>();
            frameRect.anchorMin = new Vector2(0.5f, 0.5f);
            frameRect.anchorMax = new Vector2(0.5f, 0.5f);
            frameRect.sizeDelta = new Vector2(windowWidth, windowHeight);
            frameRect.anchoredPosition = Vector2.zero;

            _windowInstance = Instantiate(windowPrefab, frame.transform);
            _windowInstance.name = windowPrefab.name;

            var rect = _windowInstance.GetComponent<RectTransform>();
            if (rect != null)
            {
                rect.anchorMin = Vector2.zero;
                rect.anchorMax = Vector2.one;
                rect.offsetMin = Vector2.zero;
                rect.offsetMax = Vector2.zero;
            }
        }

        private void Update()
        {
            Time.timeScale = timeScale;

            // PlayClipAtPoint needs a listener, and the brought-in cameras are
            // neither tagged MainCamera nor carry one, so Camera.main is null.
            if (UnityEngine.Object.FindObjectOfType<AudioListener>() == null)
            {
                Camera cam = Camera.main;
                if (cam == null && Camera.allCameras.Length > 0) cam = Camera.allCameras[0];
                if (cam != null) cam.gameObject.AddComponent<AudioListener>();
            }

            float dt = Time.unscaledDeltaTime;
            if (dt > 0f) _fpsSmoothed = Mathf.Lerp(_fpsSmoothed, 1f / dt, 0.1f);

            if (Input.GetKeyDown(KeyCode.F1)) showHud = !showHud;
            if (Input.GetKeyDown(KeyCode.R)) RespawnPlayer();

            // Slow motion sits on F9. It used to be Escape, which is also the
            // game's pause key: one press opened the menu and left the whole
            // simulation at a quarter speed, which reads as a broken frame rate
            // long after the menu is closed. Say so on the console as well, in
            // case the overlay is hidden.
            if (Input.GetKeyDown(KeyCode.F9))
            {
                timeScale = timeScale > 0.5f ? 0.25f : 1f;
                Debug.LogWarning("[DoomTestHost] time scale " + timeScale + "x (F9 toggles slow motion)");
            }
        }

        private void OnDestroy()
        {
            Time.timeScale = 1f;
            EtmrHost.Unregister(this);

            if (_env != null)
            {
                // Lua may still hold references; a failed dispose must not stop
                // the editor from leaving play mode.
                try { _env.Dispose(); }
                catch (Exception e) { Debug.LogWarning("[DoomTestHost] LuaEnv dispose: " + e.Message); }
                _env = null;
            }
        }

        public string ResolveLuaSource(string scriptName)
        {
            // The entry prefab carries its script as a TextAsset, so this is only
            // a fallback for require() style loads.
            var asset = Resources.Load<TextAsset>(scriptName);
            return asset != null ? asset.text : null;
        }

        // ----------------------------------------------------------- debug hooks

        internal void SetDebugValue(string key, string value)
        {
            if (string.IsNullOrEmpty(key)) return;
            if (!_luaValues.ContainsKey(key)) _luaOrder.Add(key);
            _luaValues[key] = value;
        }

        /// <summary>
        /// Called once Lua has created the world, so the overlay can read player
        /// state straight off the transform instead of round-tripping through Lua.
        /// </summary>
        internal void OnWorldReady(GameObject world)
        {
            if (world == null) return;
            var player = world.transform.Find("Player");
            if (player == null) return;

            _player = player;
            _controller = player.GetComponent<CharacterController>();

            // The spawn is recorded in the world root's local space. Lua moves
            // the root far below the platform's scene right after this runs, so
            // a world-space position captured here would send a respawn 10 km up.
            _spawnLocalPos = player.localPosition;
            _spawnLocalRot = player.localRotation;

            Debug.Log("[DoomTestHost] world ready, player local " +
                      player.localPosition.ToString("F2"));
        }

        private void RespawnPlayer()
        {
            if (_player == null) return;
            if (_controller != null) _controller.enabled = false;
            _player.localPosition = _spawnLocalPos;
            _player.localRotation = _spawnLocalRot;
            if (_controller != null) _controller.enabled = true;
            Debug.Log("[DoomTestHost] player reset to spawn");
        }

        /// <summary>
        /// The assigned world whose prefab carries this name, or null. The level
        /// menu asks for a world by the name its bake gave it, the same name the
        /// platform resolves out of the bundle.
        /// </summary>
        internal GameObject FindWorld(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            if (worldPrefab != null && worldPrefab.name == name) return worldPrefab;
            if (testWorldPrefab != null && testWorldPrefab.name == name) return testWorldPrefab;
            return null;
        }

        internal string WorldNames()
        {
            var names = new List<string>(2);
            if (worldPrefab != null) names.Add(worldPrefab.name);
            if (testWorldPrefab != null) names.Add(testWorldPrefab.name);
            return names.Count == 0 ? "(none)" : string.Join(", ", names.ToArray());
        }

        // ------------------------------------------------------------- overlay

        private void OnGUI()
        {
            if (!showHud) return;

            const float w = 330f;
            float h = 210f + _luaOrder.Count * 18f;
            GUILayout.BeginArea(new Rect(8f, 8f, w, h), GUI.skin.box);

            GUILayout.Label("DOOM TEST HOST");
            GUILayout.Label(string.Format("fps {0:F0}   dt {1:F1} ms   scale {2:F2} (F9){3}",
                _fpsSmoothed, Time.unscaledDeltaTime * 1000f, timeScale,
                timeScale < 0.99f ? "  SLOW MOTION" : ""));

            if (_player != null)
            {
                // Positions are shown in map units as well, because every number
                // in the WAD and in the movement code is expressed that way.
                // The world root sits far below the platform's scene, so only
                // local space matches the coordinates baked from the WAD.
                Vector3 p = _player.localPosition;
                GUILayout.Label(string.Format("pos  {0:F2} {1:F2} {2:F2}  (m, local)", p.x, p.y, p.z));
                GUILayout.Label(string.Format("pos  {0:F0} {1:F0} {2:F0}  (map units)",
                    p.x * 32f, p.y * 32f, p.z * 32f));
                GUILayout.Label(string.Format("yaw  {0:F0}", _player.eulerAngles.y));

                if (_controller != null)
                {
                    Vector3 v = _controller.velocity;
                    float flat = new Vector2(v.x, v.z).magnitude;
                    GUILayout.Label(string.Format("speed {0:F1} u/s   grounded {1}",
                        flat * 32f, _controller.isGrounded));
                }
            }
            else
            {
                GUILayout.Label("waiting for world...");
            }

            GUILayout.Space(4f);
            GUILayout.Label(string.Format("stick {0:F2} {1:F2}   alt {2:F2} {3:F2}   run {4}  strafe {5}",
                Input.GetAxisRaw("Horizontal"), Input.GetAxisRaw("Vertical"),
                Input.GetAxisRaw("JoyX2"), Input.GetAxisRaw("JoyY2"),
                Input.GetKey(KeyCode.JoystickButton4) || Input.GetKey(KeyCode.LeftShift),
                Input.GetKey(KeyCode.JoystickButton1) || Input.GetKey(KeyCode.LeftAlt)));

            for (int i = 0; i < _luaOrder.Count; i++)
            {
                string k = _luaOrder[i];
                GUILayout.Label(k + " = " + _luaValues[k]);
            }

            GUILayout.Space(4f);
            GUILayout.Label("F1 hud   R respawn   F9 slow-mo", GUI.skin.label);

            GUILayout.EndArea();
        }

        // ------------------------------------------------------------ EMRAPI

        /// <summary>
        /// Root of the fake EMRAPI. Members are reached with colon syntax from
        /// Lua exactly as on the device, so no script changes are needed to test.
        /// </summary>
        [LuaCallCSharp]
        public sealed class DoomEmrApi
        {
            private readonly DoomTestHost _host;

            public DoomSystemApi System { get; private set; }
            public DoomBundleApi Bundle { get; private set; }
            public DoomSceneApi Scene { get; private set; }
            public DoomAudioApi Audio { get; private set; }
            public DoomDebugApi Debug { get; private set; }
            public DoomInputApi Input { get; private set; }
            public DoomMpApi Multiplayer { get; private set; }

            public DoomEmrApi(DoomTestHost host)
            {
                _host = host;
                System = new DoomSystemApi();
                Bundle = new DoomBundleApi(host);
                Scene = new DoomSceneApi();
                Audio = new DoomAudioApi();
                Debug = new DoomDebugApi(host);
                Input = new DoomInputApi();
                Multiplayer = new DoomMpApi();
            }

            public void Log(string message) { UnityEngine.Debug.Log("LUA " + message); }
            public void LogWarning(string message) { UnityEngine.Debug.LogWarning("LUA " + message); }
            public void LogError(string message) { UnityEngine.Debug.LogError("LUA " + message); }
        }

        [LuaCallCSharp]
        public sealed class DoomSystemApi
        {
            public float GetDeltaTime() { return Time.deltaTime; }
            public float GetTime() { return Time.time; }
            public string GetPlatform() { return "editor"; }
            public string GetTrackingMode() { return "3dof"; }
        }

        /// <summary>
        /// Head tracking and hand gestures in the editor. The head pose comes
        /// from the main camera; the hands stay untracked unless a test turns
        /// them on through <see cref="Simulate"/>. On the device this is the
        /// platform's EMRAPI.Input (three floats for a hand position, four for
        /// its rotation, gesture names like "Pinch" and "OK").
        /// </summary>
        [LuaCallCSharp]
        public sealed class DoomInputApi
        {
            public static bool LeftTracked, RightTracked;
            public static Vector3 LeftPalm, RightPalm;
            public static string LeftGesture = "", RightGesture = "";
            public static float LeftPinch, RightPinch;

            public static void ResetHands()
            {
                LeftTracked = RightTracked = false;
                LeftPalm = RightPalm = Vector3.zero;
                LeftGesture = RightGesture = "";
                LeftPinch = RightPinch = 0f;
            }

            /// <summary>Drives one hand from the editor console or a test.</summary>
            public static void Simulate(string hand, bool tracked, float x, float y, float z,
                                        string gesture, float pinch)
            {
                if (hand == "left")
                {
                    LeftTracked = tracked; LeftPalm = new Vector3(x, y, z);
                    LeftGesture = gesture ?? ""; LeftPinch = pinch;
                }
                else if (hand == "right")
                {
                    RightTracked = tracked; RightPalm = new Vector3(x, y, z);
                    RightGesture = gesture ?? ""; RightPinch = pinch;
                }
            }

            private static Transform Head
            {
                get
                {
                    var cam = Camera.main;
                    return cam != null ? cam.transform : null;
                }
            }

            private static Vector3 Palm(string hand)
            {
                return hand == "left" ? LeftPalm : (hand == "right" ? RightPalm : Vector3.zero);
            }

            public float GetHeadPositionX() { var h = Head; return h != null ? h.position.x : 0f; }
            public float GetHeadPositionY() { var h = Head; return h != null ? h.position.y : 0f; }
            public float GetHeadPositionZ() { var h = Head; return h != null ? h.position.z : 0f; }
            public float GetHeadRotationX() { var h = Head; return h != null ? h.rotation.x : 0f; }
            public float GetHeadRotationY() { var h = Head; return h != null ? h.rotation.y : 0f; }
            public float GetHeadRotationZ() { var h = Head; return h != null ? h.rotation.z : 0f; }
            public float GetHeadRotationW() { var h = Head; return h != null ? h.rotation.w : 1f; }

            public bool IsHandTracked(string hand)
            {
                if (hand == "left") return LeftTracked;
                if (hand == "right") return RightTracked;
                return false;
            }

            public void GetHandPosition(string hand, object point,
                                        out float x, out float y, out float z)
            {
                var p = Palm(hand);
                x = p.x; y = p.y; z = p.z;
            }

            public void GetHandRotation(string hand, object point,
                                        out float x, out float y, out float z, out float w)
            {
                x = 0f; y = 0f; z = 0f; w = 1f;
            }

            public float GetHandPositionX(string hand) { return Palm(hand).x; }
            public float GetHandPositionY(string hand) { return Palm(hand).y; }
            public float GetHandPositionZ(string hand) { return Palm(hand).z; }

            public string GetHandGesture(string hand)
            {
                if (hand == "left") return LeftGesture;
                if (hand == "right") return RightGesture;
                return "";
            }

            public float GetPinchStrength(string hand)
            {
                if (hand == "left") return LeftPinch;
                if (hand == "right") return RightPinch;
                return 0f;
            }

            public bool IsGrabbing(string hand)
            {
                return IsHandTracked(hand) && GetPinchStrength(hand) > 0.6f;
            }
        }

        /// <summary>
        /// Photon deathmatch in the editor: a permissive stand-in (every call
        /// succeeds at once, events are recorded in <see cref="SentEvents"/>).
        /// A test or the console can inject a peer event through
        /// <see cref="FireEvent"/>. On the device this is the platform's
        /// EMRAPI.Multiplayer (Photon Realtime).
        /// </summary>
        [LuaCallCSharp]
        public sealed class DoomMpApi
        {
            public static readonly List<string> SentEvents = new List<string>();
            private static readonly Dictionary<string, Action<int, string>> Handlers =
                new Dictionary<string, Action<int, string>>();

            public static void Reset()
            {
                SentEvents.Clear();
                Handlers.Clear();
            }

            /// <summary>Delivers an event to the game as if a peer sent it.</summary>
            public static void FireEvent(int actor, string name, string json)
            {
                if (Handlers.TryGetValue(name, out var h)) h(actor, json);
            }

            public bool IsConnected() { return true; }
            public string GetState() { return "inroom"; }
            public void Connect(Action<bool, string> cb) { if (cb != null) cb(true, null); }
            public void ConnectWithAppId(string id, Action<bool, string> cb) { Connect(cb); }
            public void Disconnect() { }
            public void SetNickname(string nick) { }

            public void CreateRoom(string name, int maxPlayers, Action<bool, string> cb)
            {
                if (cb != null) cb(true, null);
            }
            public void JoinRoom(string name, Action<bool, string> cb)
            {
                if (cb != null) cb(true, null);
            }
            public void JoinOrCreateRoom(string name, int maxPlayers, Action<bool, string> cb)
            {
                CreateRoom(name, maxPlayers, cb);
            }
            public void JoinRandomOrCreateRoom(int maxPlayers, Action<bool, string> cb)
            {
                CreateRoom("LDOOM_DM", maxPlayers, cb);
            }
            public void LeaveRoom(Action<bool, string> cb)
            {
                if (cb != null) cb(true, null);
            }
            public void GetRoomList(Action<string, string> cb)
            {
                if (cb != null) cb("[]", null);
            }

            public bool IsInRoom() { return true; }
            public string GetRoomName() { return "LDOOM_DM"; }
            public int GetPlayerCount() { return 1; }
            public bool IsMaster() { return true; }
            public int GetLocalActor() { return 1; }
            public string GetPlayers()
            {
                return "[{\"actor\":1,\"nick\":\"DOOMER\",\"isMaster\":true,\"isLocal\":true}]";
            }

            public void SendEvent(string name, string json) { SentEvents.Add(name + " " + json); }
            public void SendEventToAll(string name, string json) { SendEvent(name, json); }
            public void SendEventTo(int actor, string name, string json) { SendEvent(name, json); }
            public void OnEvent(string name, Action<int, string> cb) { Handlers[name] = cb; }
            public void OffEvent(string name) { Handlers.Remove(name); }
            public void OnPlayerJoined(Action<int, string> cb) { }
            public void OnPlayerLeft(Action<int, string> cb) { }
            public void OnMasterChanged(Action<int> cb) { }
            public void OnDisconnected(Action<string> cb) { }
            public void SetAvatarsEnabled(bool on) { }
            public void SetSyncRate(int hz) { }

            public void SetRoomProperty(string key, string value) { }
            public string GetRoomProperty(string key) { return ""; }
            public void SetPlayerProperty(string key, string value) { }
            public string GetPlayerProperty(int actor, string key) { return ""; }
            public void OnRoomPropertyChanged(Action<string, string> cb) { }
            public void OnPlayerPropertyChanged(Action<int, string, string> cb) { }
        }

        [LuaCallCSharp]
        public sealed class DoomBundleApi
        {
            private readonly DoomTestHost _host;
            public DoomBundleApi(DoomTestHost host) { _host = host; }

            public bool IsLoaded() { return true; }

            /// <summary>
            /// Stands in for loading a prefab out of the app's AssetBundle. Serves
            /// whichever world the script asks for by name - the level menu picks
            /// between them at runtime - so a name mismatch is reported rather
            /// than quietly handing back the wrong map.
            /// </summary>
            public GameObject Instantiate(string name)
            {
                var prefab = _host.FindWorld(name);
                bool isWorld = prefab != null;

                // Anything else the bundle carries (music track prefabs, the
                // VR/lobby quads) is served straight from the generated
                // folder, so the editor test follows the same prefab names
                // the device resolves. Previously only the two worlds were
                // served and every other request logged an error and got null.
                if (prefab == null) prefab = LoadGenerated(name);
                if (prefab == null)
                {
                    UnityEngine.Debug.LogError(
                        "[DoomTestHost] Bundle:Instantiate cannot serve '" + name +
                        "' - assigned worlds: " + _host.WorldNames());
                    return null;
                }

                var go = UnityEngine.Object.Instantiate(prefab);
                go.name = prefab.name;
                if (isWorld) _host.OnWorldReady(go);
                return go;
            }

#if UNITY_EDITOR
            private static GameObject LoadGenerated(string name)
            {
                return UnityEditor.AssetDatabase.LoadAssetAtPath<GameObject>(
                    "Assets/Doom/Generated/App/" + name + ".prefab");
            }
#else
            private static GameObject LoadGenerated(string name) { return null; }
#endif

            public GameObject LoadAsset(string name)
            {
                var prefab = _host.FindWorld(name);
                return prefab != null ? prefab : LoadGenerated(name);
            }
        }

        /// <summary>
        /// Sound effects in the editor. The device reads the app's WAV files
        /// through the shell's audio module; here the same files are read from
        /// the packed build folder (EtmrApps/build/&lt;app&gt;/sounds), so a
        /// shot or a pickup can be checked by ear without packaging.
        /// </summary>
        [LuaCallCSharp]
        public sealed class DoomAudioApi
        {
            private static string _root;
            private static readonly Dictionary<string, AudioClip> Clips =
                new Dictionary<string, AudioClip>();

            public void Play(string path)
            {
                AudioClip clip = Get(path);
                if (clip == null) return;
                var go = new GameObject("DoomAudio");
                var source = go.AddComponent<AudioSource>();
                source.clip = clip;
                source.spatialBlend = 0f;
                source.Play();
                UnityEngine.Object.Destroy(go, clip.length + 0.1f);
            }

            public void PlayAtPoint(string path, float x, float y, float z)
            {
                AudioClip clip = Get(path);
                if (clip == null) return;
                AudioSource.PlayClipAtPoint(clip, new Vector3(x, y, z));
            }

            private static AudioClip Get(string path)
            {
                if (string.IsNullOrEmpty(path)) return null;
                string name = Path.GetFileName(path);
                if (Clips.TryGetValue(name, out AudioClip cached)) return cached;

                string root = SoundsRoot();
                string file = root.Length == 0 ? null : Path.Combine(root, name);
                if (file == null || !File.Exists(file))
                {
                    Debug.LogWarning("[DoomTestHost] sound not found: " + path +
                                     " (looked in " + (root.Length == 0 ? "no build folder" : root) + ")");
                    return null;
                }
                AudioClip clip = ReadWav(file);
                Clips[name] = clip;
                return clip;
            }

            private static string SoundsRoot()
            {
                if (_root != null) return _root;
                _root = "";
                string project = Path.GetDirectoryName(Application.dataPath);
                string builds = Path.Combine(project, "EtmrApps", "build");
                if (Directory.Exists(builds))
                {
                    foreach (string dir in Directory.GetDirectories(builds))
                    {
                        string sounds = Path.Combine(dir, "sounds");
                        if (Directory.Exists(sounds)) { _root = sounds; break; }
                    }
                }
                return _root;
            }

            /// <summary>Reads a PCM WAV (16-bit here) into a clip.</summary>
            private static AudioClip ReadWav(string file)
            {
                byte[] bytes = File.ReadAllBytes(file);
                if (bytes.Length < 44 || Encoding.ASCII.GetString(bytes, 0, 4) != "RIFF") return null;

                int channels = BitConverter.ToInt16(bytes, 22);
                int rate = BitConverter.ToInt32(bytes, 24);
                int bits = BitConverter.ToInt16(bytes, 34);
                int dataAt = -1, dataSize = 0;
                int pos = 12;
                while (pos + 8 <= bytes.Length)
                {
                    string id = Encoding.ASCII.GetString(bytes, pos, 4);
                    int size = BitConverter.ToInt32(bytes, pos + 4);
                    if (id == "data") { dataAt = pos + 8; dataSize = size; break; }
                    pos += 8 + size + (size & 1);
                }
                if (dataAt < 0 || bits != 16 || channels < 1) return null;
                dataSize = Math.Min(dataSize, bytes.Length - dataAt);
                int count = dataSize / 2;
                var samples = new float[count];
                for (int i = 0; i < count; i++)
                    samples[i] = BitConverter.ToInt16(bytes, dataAt + i * 2) / 32768f;

                var clip = AudioClip.Create(Path.GetFileNameWithoutExtension(file),
                                            count / channels, channels, rate, false);
                clip.SetData(samples, 0);
                return clip;
            }
        }

        [LuaCallCSharp]
        public sealed class DoomSceneApi
        {
            public void SetPosition(GameObject go, float x, float y, float z)
            {
                if (go != null) go.transform.position = new Vector3(x, y, z);
            }

            /// <summary>The lobby/VR menus tint rows through this call.</summary>
            public void SetColor(GameObject go, float r, float g, float b, float a)
            {
                if (go == null) return;
                var rend = go.GetComponent<Renderer>();
                if (rend != null && rend.material != null)
                    rend.material.color = new Color(r, g, b, a);
            }

            /// <summary>
            /// No tracked head in the editor: hang the object from the main
            /// camera (or a stand-in at the origin), which is enough to drive
            /// the launcher panel and the VR menu/quads from the keyboard.
            /// </summary>
            public void AttachToHeadAt(GameObject go, float x, float y, float z)
            {
                if (go == null) return;
                var cam = Camera.main;
                Transform head = cam != null ? cam.transform : null;
                if (head == null)
                {
                    var holder = GameObject.Find("TestHead");
                    if (holder == null) holder = new GameObject("TestHead");
                    head = holder.transform;
                }
                go.transform.SetParent(head, false);
                go.transform.localPosition = new Vector3(x, y, z);
            }

            public void SetRotation(GameObject go, float x, float y, float z)
            {
                if (go != null) go.transform.rotation = Quaternion.Euler(x, y, z);
            }

            /// <summary>
            /// Hand attachment in the editor: there is no tracked hand, so the
            /// object is hung off the head at a fixed palm offset on the right
            /// and mirrored on the left. The game moves its gun itself from
            /// EMRAPI.Input, so this only keeps the API surface complete.
            /// </summary>
            public void AttachToHand(GameObject go, string hand, object point)
            {
                if (go == null) return;
                AttachToHeadAt(go, 0f, 0f, 0f);
                float side = hand == "left" ? -0.25f : 0.25f;
                go.transform.localPosition = new Vector3(side, -0.15f, 0.45f);
            }

            public void AttachToHandSmooth(GameObject go, string hand, object point,
                                           float posLerp, float rotLerp)
            {
                AttachToHand(go, hand, point);
            }

            public void DetachFromHand(GameObject go)
            {
                if (go != null) go.transform.SetParent(null, false);
            }

            public void Destroy(GameObject go)
            {
                if (go != null) UnityEngine.Object.Destroy(go);
            }

            public GameObject Find(string name) { return GameObject.Find(name); }
        }

        /// <summary>
        /// Editor-only channel for the game to report internal state. On the
        /// device EMRAPI has no Debug member, so Lua guards every call and the
        /// reporting simply does not happen there.
        /// </summary>
        [LuaCallCSharp]
        public sealed class DoomDebugApi
        {
            private readonly DoomTestHost _host;
            public DoomDebugApi(DoomTestHost host) { _host = host; }

            public void Set(string key, string value) { _host.SetDebugValue(key, value); }
        }
    }
}