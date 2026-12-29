// CraftPilotClient - the local pilot (any machine with a UI: host or client). Graphics/input only, no gameplay
// decisions: everything goes to the server as PilotRequestMessage / PilotInputMessage.
//
// TEST BUILD controls (draft layout; the real build gets its own rebindable menu):
//   F7       take control of the selected flight's lead craft / give it back
//   mouse    MOUSE AIM (War Thunder style, Wit 2026-12-18): the mouse turns the camera, the camera's forward is
//            the aim, and the server turns the nose toward it at the vanilla turn rate (FaceDirection = the
//            "instructor"). Cursor is locked and hidden while piloting. HUD: circle = aim, cross = where the nose is.
//   W / S    throttle up / down (0..100 % of the craft's current max speed; flight lifted Idle -> Cruise)
//            NEWTONIAN (N key; server says DriveMode.Newtonian; Wit 2026-12-18): no throttle, the craft
//            keeps its momentum. W held = main engine burn along the nose, S held = flip and kill velocity (the
//            server turns the nose against the motion and brakes to a stop; mouse aim is ignored while S is held),
//            Q / E = RCS strafe left / right, R / F = RCS strafe up / down (Space stays the vanilla tac map).
//   L-Shift  tap = afterburner on, tap again = off (Wit 2026-12-18: toggle, and the ONLY way to get afterburner;
//            vanilla group afterburner, the server keeps the lead in Cruise so Combat mode cannot switch it on)
//   A / D    roll (rolls the camera frame; the craft follows)
//   L-Alt    hold = look around without moving the aim; scroll zoom only works while held (key to be discussed).
//            While held, X and C pick the track nearest the SCREEN CENTRE (white ( ) mark) instead of the aim circle.
//   LMB      fire the fixed guns (only them; Wit 2026-12-18)
//   X        lock the enemy track nearest the aim circle (it becomes the craft's attack target); X again = unlock
//   C        TurretLock (Wit 2026-12-18): mark the track nearest the aim circle (ships too) for the BaltazarPD
//            turrets; turrets that can reach it shoot it first, the rest keep doing PD. C again = clear. HUD: orange
//            ( ) "TurretLock" with range. Craft without BaltazarPD: C does nothing (short notice only).
//            Turrets are never fired by LMB; with no TurretLock they do normal BaltazarPD point defence.
//   N        switch between normal flight (DEFAULT on take) and Newtonian, any fighter (Viper Doctrine Newtonian
//            Vipers start Newtonian)
//   B        return to base (was R; moved for the Newtonian R/F strafe, Wit 2026-12-18): the AI takes the craft home with a vanilla RTB order; the camera stays in the cockpit
//            view with the controls cut (ride-along; Alt still looks around). F7 leaves the ride-along.
//            Only from piloting: a vanilla RTB of a flight you are not flying never starts it (Wit 2026-12-18).
//            HUD: red [ ] = locked target with range; yellow <> = gun lead and yellow + = gun line at that range
//            (put the yellow + on the <>), guns armed only. Green + = nose at long range, O = mouse aim.
//   RMB      fire one missile at the locked track from the first enabled group (2..9 order)
//   1        arm / disarm the fixed guns (stores page gun icon green = armed, grey = safe)
//   2..9     turn missile groups on/off on the stores page (CraftPilotStores)
// Auto bank: while the aim is off the nose, the craft banks so the turn is "up" for it (fighter style), blending
// back to the camera's up when the aim is reached.
//
// Camera: ImprovedOrbitCamera with tracking OFF; every frame we place the rig ourselves: _pan.rotation = aim direction
// rolled like the craft (Wit 2026-12-18, smoothed),
// _pivot = identity, rig position = craft + view up * (zoom * LiftRatio) so the craft sits a little below the aim
// circle. Vanilla rotation/zoom/handicam are frozen (SetManualRotationFreeze), keyboard strafing frozen
// (SetManualStrafeFreeze); with no tracking and no strafing, vanilla LateUpdate leaves the rig position alone.
// Vanilla key controls (Keymap.IsControlLevel/Down/Up) return false except tactical view, chat, player list, pause,
// game speed and UI brevity. Selection is cleared on take and blocked while piloting (CraftPilotPatches
// SetSelected_Prefix); the flight's sensor context is given to the HUD so hovered tracks show RNG.
//
// HUD: a plain text line (IMGUI) for the test only. The real HUD follows the vanilla-sprites-only rule.
//
// UI focus (verified in ClaudeCode\Nebulous 2026-12-18): GameManager.GamePaused (public, true while the Esc menu is
// open), SkirmishGameManager.UI.Chat.IsOpen (public ChatWindow), UI.UIKeyboardBlocker.KeyboardBlocked (public static,
// true while a vanilla text field has focus). While the Esc menu is open the cursor is freed and no pilot input is
// read; while chat or a text field has focus the pilot KEYS are ignored (mouse aim and LMB/RMB keep working).
//
// Verified: SkirmishGameManager.Instance.CameraRig (ImprovedOrbitCamera); ImprovedOrbitCamera.GetMouseRay(),
// SetTracking(ISelectable, float overrideZoomMin, float? overrideTweenTime = null), SetManualStrafeFreeze(bool);
// HumanSkirmishPlayer.Selected (ISelectable; SpacecraftGroup implements it); NetworkClient.localPlayer,
// NetworkClient.spawned; SpacecraftGroup.LeadCraft / BoundingRadius; Spacecraft.Movement.Velocity.

using System;
using Cameras;
using Game;
using Mirror;
using Networking;
using SmallCraft;
using UI.Controls;
using UnityEngine;
using Utility.Localization;

namespace AndrakeCraftPilot
{
    internal static class CraftPilotClient
    {
        private const KeyCode ToggleKey = KeyCode.F7;
        private const float SendRate = 30f;
        private const float ThrottleRate = 0.5f;  // per second
        private const float RollRate = 90f;       // degrees per second
        private const float HandlerRefreshInterval = 2f;
        private const float RequestTimeout = 3f;
        private const KeyCode AfterburnerKey = KeyCode.LeftShift;
        private const KeyCode FreeLookKey = KeyCode.LeftAlt;
        private const KeyCode LockKey = KeyCode.X;
        private const KeyCode TurretLockKey = KeyCode.C;
        private const KeyCode RtbKey = KeyCode.B;
        private const KeyCode NewtonianTestKey = KeyCode.N;
        // Newtonian driver keys (Wit 2026-12-18)
        private const KeyCode BurnKey = KeyCode.W;
        private const KeyCode BrakeKey = KeyCode.S;
        private const KeyCode StrafeLeftKey = KeyCode.Q;
        private const KeyCode StrafeRightKey = KeyCode.E;
        private const KeyCode StrafeUpKey = KeyCode.R;
        private const KeyCode StrafeDownKey = KeyCode.F;
        private const float MouseSensitivity = 2.5f; // degrees per unit of Input.GetAxis("Mouse X/Y")
        private const float LiftRatio = 0.18f;       // camera height above the craft, as a fraction of the zoom
        private const float BankFullAngle = 30f;     // aim this far off the nose = full bank into the turn
        private const float BankMax = 0.9f;          // 0..1 how far the up vector leans into the turn at full bank
        private const float BankRate = 180f;         // degrees per second the craft's commanded up may turn
        private const float LookReturnSharpness = 8f; // 1/s, free look swinging back after Alt is released
        private const float CameraRollSharpness = 10f; // 1/s, camera roll catching up with the craft's roll

        private static uint _craftId;
        private static Spacecraft _craft;
        private static bool _pending;
        private static float _pendingSince;
        private static bool _active;
        private static float _throttle;
        private static bool _gunsArmed = true;
        private static bool _afterburner;  // Left Shift toggle; off on every take
        private static ushort _turretLockId; // TurretLock track ID from the server (0 = none), HUD only
        private static bool _freeLook;       // Alt held this frame: X / C pick along the camera's look (Wit 2026-12-18)
        private static bool _newtonian;    // server flies this craft with the Newtonian driver (PilotStateMessage.Mode)
        private static CraftPilotServer.NewtonKeys _keysHeld; // Newtonian keys held this frame
        private static Vector3 _up;
        private static Quaternion _view = Quaternion.identity;  // mouse aim frame: forward = aim, up = rest up
        private static Quaternion _look = Quaternion.identity;  // Alt free-look offset on top of _view
        private static Vector3 _camUp = Vector3.up;              // camera up: follows the craft's roll (smoothed)
        private static CursorLockMode _savedLock;
        private static bool _savedVisible;
        private static bool _menuOpen;   // Esc menu open: cursor freed, no pilot input at all
        private static bool _keysBlocked; // Esc menu, chat or a focused text field: pilot keys ignored
        private static ushort _seq;
        private static float _nextSend;
        private static float _handlerTimer;
        private static string _notice;
        private static object _context; // sensor context we gave the HUD (range readouts on hovered tracks)
        private static float _noticeUntil;

        internal static bool Active => _active;
        internal static bool Viewing => _active || _riding;   // cockpit camera up (piloting or RTB ride-along)
        private static bool _riding;
        internal static bool GunsArmed => _gunsArmed;
        internal static Spacecraft Craft => _active ? _craft : null;
        // True while pilot keys must be ignored (Esc menu, chat, focused text field). Used by CraftPilotStores too.
        internal static bool KeysBlocked => _keysBlocked;

        // ------------------------------------------------------------------ key block

        internal static bool BlocksControl(BindableControls control)
        {
            if (!_active && !_riding) return false;
            switch (control)
            {
                case BindableControls.ToggleTacticalView:
                case BindableControls.OpenChat:
                case BindableControls.OpenPlayerList:
                case BindableControls.ActivePause:
                case BindableControls.IncreaseGameSpeed:
                case BindableControls.DecreaseGameSpeed:
                case BindableControls.CycleUIBrevity:
                    return false;
                default:
                    return true;
            }
        }

        // ------------------------------------------------------------------ server -> client

        internal static void OnState(PilotStateMessage msg)
        {
            try
            {
                // Every peer must use the same send interval for this craft (the client rebuilds velocity from it).
                // On a host the server side already set it on the same object.
                if (!NetworkServer.active && msg.SendInterval > 0f
                    && NetworkClient.spawned.TryGetValue(msg.CraftNetId, out NetworkIdentity id) && id != null)
                {
                    SplineNetworkTransform spline = id.GetComponent<SplineNetworkTransform>();
                    if (spline != null)
                    {
                        spline.ServerSendInterval = msg.SendInterval;
                        SetPilotBuffer(spline, msg.Piloted);
                    }
                }

                if (msg.CraftNetId != _craftId) return;
                if (msg.Piloted)
                {
                    bool newtonian = msg.Mode == (byte)CraftPilotServer.DriveMode.Newtonian;
                    if (_active && newtonian != _newtonian)
                    {
                        Notice(newtonian ? "$ANDRAKE_CRAFTPILOT_NEWTON_ON|Newtonian flight.|" : "$ANDRAKE_CRAFTPILOT_NEWTON_OFF|Normal flight.|");
                        BaseCraftMovement mv = _craft != null ? _craft.Movement : null;
                        if (!newtonian && mv != null && mv.MaxSpeed > 0.01f) _throttle = Mathf.Clamp01(mv.Velocity.magnitude / mv.MaxSpeed);
                    }
                    _newtonian = newtonian;
                    if (_pending) Begin(msg.CraftNetId);
                }
                else if (_pending || _active)
                {
                    End((CraftPilotServer.Reason)msg.Reason);
                }
            }
            catch (Exception e)
            {
                Debug.LogError("[CraftPilot] State message failed: " + e);
            }
        }

        // Remote peers only (P2P test 2026-12-18: the piloted craft looked jittery on the client). Vanilla buffers
        // ServerSendInterval x _bufferTimeMultiplier of snapshots before playing them back; at the pilot rate (0.05 s)
        // with the prefab multiplier that is only ~50 ms, less than normal internet jitter on the unreliable channel,
        // so playback keeps running dry and catching up. While piloted the buffer is PilotBufferMultiplier snapshots
        // (150 ms); the catch-up threshold is raised with it (vanilla OnValidate rule: >= multiplier + 3), otherwise a
        // normally filled buffer would trigger catch-up all the time. Prefab values come back on release.
        // Verified SplineNetworkTransform: BufferTime = ServerSendInterval * _bufferTimeMultiplier (private int),
        // SnapshotInterpolation.Compute(..., BufferTime, buffer, _catchupThreshold (private int), _catchupMultiplier, ...).
        private const int PilotBufferMultiplier = 3;
        private static readonly System.Collections.Generic.Dictionary<SplineNetworkTransform, (int mult, int catchup)> _savedBuffers
            = new System.Collections.Generic.Dictionary<SplineNetworkTransform, (int, int)>();

        private static void SetPilotBuffer(SplineNetworkTransform spline, bool piloted)
        {
            if (piloted)
            {
                if (!_savedBuffers.ContainsKey(spline))
                    _savedBuffers[spline] = (CraftPilotAccess.GetSplineBufferMultiplier(spline), CraftPilotAccess.GetSplineCatchup(spline));
                CraftPilotAccess.SetSplineBuffer(spline, PilotBufferMultiplier, Mathf.Max(_savedBuffers[spline].catchup, PilotBufferMultiplier + 3));
            }
            else if (_savedBuffers.TryGetValue(spline, out var saved))
            {
                CraftPilotAccess.SetSplineBuffer(spline, saved.mult, saved.catchup);
                _savedBuffers.Remove(spline);
            }
        }

        // ------------------------------------------------------------------ per frame

        internal static void Update()
        {
            if (!NetworkClient.active)
            {
                if (_active || _pending || _riding) End(CraftPilotServer.Reason.Disconnected);
                _handlerTimer = 0f;
                return;
            }

            _handlerTimer -= Time.unscaledDeltaTime;
            if (_handlerTimer <= 0f)
            {
                _handlerTimer = HandlerRefreshInterval;
                CraftPilotNet.RegisterClientHandler();
            }

            if (Input.GetKeyDown(ToggleKey) && _riding && !_keysBlocked)
            {
                StopRiding(CraftPilotServer.Reason.Released);
                return;
            }
            if (_riding)
            {
                RideUpdate();
                return;
            }

            if (Input.GetKeyDown(ToggleKey))
            {
                if (_active || _pending) SendRequest(_craftId, false);
                else TryRequestSelected();
            }

            if (_pending && Time.unscaledTime - _pendingSince > RequestTimeout)
            {
                // Tell the server we gave up, so a late "yes" does not leave the craft held with nobody flying it.
                SendRequest(_craftId, false);
                _pending = false;
                Notice("$ANDRAKE_CRAFTPILOT_NO_ANSWER|No answer from the server.|");
            }

            if (!_active) return;

            if (_craft == null || !_craft.gameObject.activeInHierarchy || _craft.IsDead)
            {
                End(CraftPilotServer.Reason.CraftLost);
                return;
            }
            if (CraftPilotServer.GameOver())
            {
                End(CraftPilotServer.Reason.GameOver); // match ended: camera, cursor and stores page go back to vanilla
                return;
            }

            UpdateUiFocus();
            ReadInput();
            UpdateCamera();
            KeepSensorContext();

            if (Time.unscaledTime >= _nextSend)
            {
                _nextSend = Time.unscaledTime + 1f / SendRate;
                SendInput();
            }
        }

        private static void TryRequestSelected()
        {
            HumanSkirmishPlayer player = NetworkClient.localPlayer != null ? NetworkClient.localPlayer.GetComponent<HumanSkirmishPlayer>() : null;
            // A flight, or one craft of it (Wit's P2P test 2026-12-18 selected a single Spacecraft): its flight's lead.
            SpacecraftGroup group = player != null ? player.Selected as SpacecraftGroup : null;
            if (group == null && player != null && player.Selected is Spacecraft picked) group = picked.Group;
            Spacecraft lead = group != null ? group.LeadCraft : null;
            if (lead == null)
            {
                // TEST diagnostics: say what was selected so a refusal here can be told apart from a missing lead.
                string what = player == null ? "no local player"
                    : player.Selected == null ? "nothing selected"
                    : group == null ? "selected: " + player.Selected.GetType().Name
                    : "flight has no lead craft (members " + group.MemberCount + ")";
                Debug.Log("[CraftPilot] F7 ignored: " + what + ".");
                Notice("$ANDRAKE_CRAFTPILOT_SELECT_FLIGHT|Select a craft flight first.|");
                _notice += " (" + what + ")";
                return;
            }
            _craftId = lead.netId;
            _craft = lead;
            _pending = true;
            _pendingSince = Time.unscaledTime;
            SendRequest(_craftId, true);
        }

        private static void SendRequest(uint netId, bool take)
        {
            if (netId == 0u) return;
            NetworkClient.Send(new PilotRequestMessage { CraftNetId = netId, Take = take }, Channels.Reliable);
        }

        private static void Begin(uint netId)
        {
            if (_craft == null || _craft.netId != netId)
            {
                NetworkClient.spawned.TryGetValue(netId, out NetworkIdentity id);
                _craft = id != null ? id.GetComponent<Spacecraft>() : null;
                if (_craft == null)
                {
                    // We cannot fly it: give it back (the server's answer ends the pending request).
                    SendRequest(netId, false);
                    return;
                }
            }
            _pending = false;
            _active = true;
            _up = _craft.transform.up;
            _view = _craft.transform.rotation;
            _look = Quaternion.identity;
            _camUp = _craft.transform.up;
            _savedLock = Cursor.lockState;
            _savedVisible = Cursor.visible;
            _menuOpen = false;
            _keysBlocked = false;
            _afterburner = false;
            _turretLockId = 0;
            Cursor.lockState = CursorLockMode.Locked;
            Cursor.visible = false;
            BaseCraftMovement m = _craft.Movement;
            _throttle = m != null && m.MaxSpeed > 0.01f ? Mathf.Clamp01(m.Velocity.magnitude / m.MaxSpeed) : 0f;

            ImprovedOrbitCamera cam = Camera();
            if (cam != null)
            {
                SpacecraftGroup group = _craft.Group;
                cam.SetTracking(null, 0f);
                if (group != null) cam.ZoomAbsolute(group.BoundingRadius * 3f);
                cam.SetManualStrafeFreeze(true);
                cam.SetManualRotationFreeze(true);
            }
            UpdateCamera();

            HumanSkirmishPlayer player = NetworkClient.localPlayer != null ? NetworkClient.localPlayer.GetComponent<HumanSkirmishPlayer>() : null;
            if (player != null) player.ClearSelectionAndHover();
            _context = null;
            KeepSensorContext();
            Notice("$ANDRAKE_CRAFTPILOT_TAKEN|You have control.|");
        }

        private static void End(CraftPilotServer.Reason reason)
        {
            // RTB key: the server handed the craft to the AI; keep the cockpit camera, cut the controls.
            if (reason == CraftPilotServer.Reason.ReturningToBase && _active && _craft != null && !_craft.IsDead)
            {
                _active = false;
                _pending = false;
                _riding = true;
                Notice("$ANDRAKE_CRAFTPILOT_RTB|Returning to base. [F7] leave the cockpit view.|");
                return;
            }
            bool wasActive = _active || _riding;
            _riding = false;
            if (wasActive && _context != null)
            {
                SkirmishGameManager gmEnd = SkirmishGameManager.Instance;
                if (gmEnd != null) gmEnd.SetSelectedSensorContext(null);
            }
            _context = null;
            Vector3 lastForward = _craft != null ? _craft.transform.forward : Vector3.forward;
            _active = false;
            _pending = false;
            _craft = null;
            _craftId = 0u;
            _newtonian = false;
            _turretLockId = 0;
            _freeLook = false;
            _keysHeld = CraftPilotServer.NewtonKeys.None;
            _menuOpen = false;
            _keysBlocked = false;
            if (wasActive)
            {
                Cursor.lockState = _savedLock;
                Cursor.visible = _savedVisible;
                ImprovedOrbitCamera cam = Camera();
                if (cam != null)
                {
                    cam.SetManualStrafeFreeze(false);
                    cam.SetManualRotationFreeze(false);
                    // Back to a level vanilla view along the last heading (no roll; tilt inside vanilla's 85 deg limit).
                    float pan = Mathf.Atan2(lastForward.x, lastForward.z) * Mathf.Rad2Deg;
                    float tilt = Mathf.Clamp(-Mathf.Asin(Mathf.Clamp(lastForward.y, -1f, 1f)) * Mathf.Rad2Deg + 20f, -80f, 80f);
                    cam.SetLookAngles(pan, tilt);
                }
            }
            Notice(ReasonText(reason));
        }

        // RTB ride-along: the camera follows the craft's nose and roll, nothing is sent. Alt looks around / zooms.
        private static void RideUpdate()
        {
            if (_craft == null || !_craft.gameObject.activeInHierarchy || _craft.IsDead || !_craft.IsFlying)
            {
                StopRiding(CraftPilotServer.Reason.Released); // landed (or lost): back to the vanilla camera
                return;
            }
            if (CraftPilotServer.GameOver())
            {
                StopRiding(CraftPilotServer.Reason.GameOver);
                return;
            }
            UpdateUiFocus();
            float dt = Time.unscaledDeltaTime;
            if (!_menuOpen && !_keysBlocked && Input.GetKey(FreeLookKey))
                _look = _look * Quaternion.Euler(-Input.GetAxis("Mouse Y") * MouseSensitivity, Input.GetAxis("Mouse X") * MouseSensitivity, 0f);
            else
                _look = Quaternion.Slerp(_look, Quaternion.identity, 1f - Mathf.Exp(-LookReturnSharpness * dt));
            _view = Quaternion.Slerp(_view, _craft.transform.rotation, 1f - Mathf.Exp(-CameraRollSharpness * dt));
            UpdateCamera();
            KeepSensorContext();
        }

        private static void StopRiding(CraftPilotServer.Reason reason)
        {
            _riding = false;
            _active = true; // let End restore cursor, camera and HUD context exactly as after piloting
            End(reason);
        }

        // Esc menu: free the cursor so the menu can be clicked, lock it again when the menu closes. Also works out
        // whether the pilot keys must be ignored this frame (menu, chat, focused text field).
        private static void UpdateUiFocus()
        {
            SkirmishGameManager gm = SkirmishGameManager.Instance;
            bool menu = gm != null && gm.GamePaused;
            bool typing = global::UI.UIKeyboardBlocker.KeyboardBlocked
                          || (gm != null && gm.UI != null && gm.UI.Chat != null && gm.UI.Chat.IsOpen);
            _keysBlocked = menu || typing;
            if (menu == _menuOpen) return;
            _menuOpen = menu;
            Cursor.lockState = menu ? CursorLockMode.None : CursorLockMode.Locked;
            Cursor.visible = menu;
        }

        private static void ReadInput()
        {
            float dt = Time.unscaledDeltaTime;
            bool keys = !_keysBlocked;  // pilot keys
            bool mouse = !_menuOpen;    // mouse aim and buttons
            if (keys && Input.GetKeyDown(KeyCode.Alpha1)) _gunsArmed = !_gunsArmed;
            if (keys && Input.GetKeyDown(AfterburnerKey)) _afterburner = !_afterburner;
            if (keys && Input.GetKeyDown(LockKey)) SendCommand(CraftPilotServer.Command.Lock, null);
            if (keys && Input.GetKeyDown(TurretLockKey)) SendCommand(CraftPilotServer.Command.TurretLock, null);
            if (keys && Input.GetKeyDown(NewtonianTestKey)) SendCommand(CraftPilotServer.Command.ToggleNewtonian, null);
            if (keys && Input.GetKeyDown(RtbKey)) SendCommand(CraftPilotServer.Command.ReturnToBase, null);
            if (mouse && Input.GetMouseButtonDown(1)) SendCommand(CraftPilotServer.Command.FireMissile, CraftPilotStores.EnabledMissileTypes());
            _keysHeld = CraftPilotServer.NewtonKeys.None;
            if (_newtonian)
            {
                if (keys && Input.GetKey(BurnKey)) _keysHeld |= CraftPilotServer.NewtonKeys.Burn;
                if (keys && Input.GetKey(BrakeKey)) _keysHeld |= CraftPilotServer.NewtonKeys.Brake;
                if (keys && Input.GetKey(StrafeLeftKey)) _keysHeld |= CraftPilotServer.NewtonKeys.Left;
                if (keys && Input.GetKey(StrafeRightKey)) _keysHeld |= CraftPilotServer.NewtonKeys.Right;
                if (keys && Input.GetKey(StrafeUpKey)) _keysHeld |= CraftPilotServer.NewtonKeys.Up;
                if (keys && Input.GetKey(StrafeDownKey)) _keysHeld |= CraftPilotServer.NewtonKeys.Down;
            }
            else
            {
                if (keys && Input.GetKey(KeyCode.W)) _throttle += ThrottleRate * dt;
                if (keys && Input.GetKey(KeyCode.S)) _throttle -= ThrottleRate * dt;
                _throttle = Mathf.Clamp01(_throttle);
            }

            // Mouse: turns the aim frame, or (Alt held) only the look offset.
            float mx = mouse ? Input.GetAxis("Mouse X") * MouseSensitivity : 0f;
            float my = mouse ? Input.GetAxis("Mouse Y") * MouseSensitivity : 0f;
            bool freeLook = keys && Input.GetKey(FreeLookKey);
            _freeLook = freeLook;
            if (freeLook) _look = _look * Quaternion.Euler(-my, mx, 0f);
            else
            {
                // Mouse moves the aim in SCREEN axes, and the screen rolls with the craft (Wit 2026-12-18), so turn
                // the aim inside the displayed frame and keep the aim frame's own up (rest up for auto bank).
                Quaternion shown = Shown();
                Vector3 newFwd = shown * (Quaternion.Euler(-my, mx, 0f) * Vector3.forward);
                Vector3 keepUp = Vector3.ProjectOnPlane(_view * Vector3.up, newFwd);
                if (keepUp.sqrMagnitude < 1e-4f) keepUp = shown * Vector3.up;
                _view = Quaternion.LookRotation(newFwd, keepUp);
                _look = Quaternion.Slerp(_look, Quaternion.identity, 1f - Mathf.Exp(-LookReturnSharpness * dt));
            }

            // A / D roll the whole frame (camera and the craft's rest up).
            float roll = 0f;
            if (keys && Input.GetKey(KeyCode.A)) roll += 1f;
            if (keys && Input.GetKey(KeyCode.D)) roll -= 1f;
            if (roll != 0f) _view = _view * Quaternion.Euler(0f, 0f, roll * RollRate * dt);
            _view = Quaternion.Normalize(_view);

            // Commanded up for the craft: the frame's up, leaning toward the turn while the aim is off the nose.
            Vector3 forward = _craft.transform.forward;
            Vector3 aim = _view * Vector3.forward;
            Vector3 restUp = Vector3.ProjectOnPlane(_view * Vector3.up, forward);
            if (restUp.sqrMagnitude < 1e-4f) restUp = _craft.transform.up;
            restUp.Normalize();
            Vector3 target = restUp;
            Vector3 lateral = Vector3.ProjectOnPlane(aim, forward);
            float off = Vector3.Angle(forward, aim);
            if (off > 2f && lateral.sqrMagnitude > 1e-4f)
                target = Vector3.Slerp(restUp, lateral.normalized, Mathf.Clamp01(off / BankFullAngle) * BankMax);

            _up = Vector3.ProjectOnPlane(_up, forward);
            if (_up.sqrMagnitude < 1e-4f) _up = _craft.transform.up;
            _up = Vector3.RotateTowards(_up.normalized, target, BankRate * Mathf.Deg2Rad * dt, 0f);
            _up = Vector3.ProjectOnPlane(_up, forward);
            if (_up.sqrMagnitude < 1e-4f) _up = _craft.transform.up;
            _up.Normalize();
        }

        // With nothing selected the HUD uses the team-wide track provider, which has no position, so hovered tracks show
        // no RNG line. Vanilla selecting a flight calls SetSelectedSensorContext(group.Context) (SpacecraftGroup
        // SetSelected); we do the same for the piloted flight and re-apply when the group's context object changes.
        private static void KeepSensorContext()
        {
            SkirmishGameManager gm = SkirmishGameManager.Instance;
            SpacecraftGroup group = _craft != null ? _craft.Group : null;
            if (gm == null || group == null) return;
            var ctx = group.Context;
            if (ReferenceEquals(ctx, _context)) return;
            _context = ctx;
            gm.SetSelectedSensorContext(ctx);
        }

        // Places the vanilla rig every frame (tracking off): rotation = aim frame x free-look offset, position a bit
        // above the craft in that frame so the craft sits under the aim circle. Scroll zoom only while Alt is held.
        private static void UpdateCamera()
        {
            ImprovedOrbitCamera cam = Camera();
            if (cam == null || _craft == null) return;
            Transform pan = CraftPilotAccess.CameraPan.GetValue(cam) as Transform;
            Transform pivot = CraftPilotAccess.CameraPivot.GetValue(cam) as Transform;
            if (pan == null || pivot == null) return;

            if (!_keysBlocked && Input.GetKey(FreeLookKey))
            {
                float scroll = Input.GetAxis("Mouse ScrollWheel");
                if (scroll != 0f) cam.Zoom(scroll);
            }

            _camUp = Vector3.Slerp(_camUp, _craft.transform.up, 1f - Mathf.Exp(-CameraRollSharpness * Time.unscaledDeltaTime)).normalized;
            Quaternion rot = Shown() * _look;
            pan.rotation = rot;
            pivot.localRotation = Quaternion.identity;
            cam.transform.position = _craft.transform.position + rot * Vector3.up * (cam.CurrentZoom * LiftRatio);
        }

        // Displayed camera frame: looks along the aim, rolled like the craft.
        private static Quaternion Shown()
        {
            Vector3 fwd = _view * Vector3.forward;
            Vector3 up = Vector3.ProjectOnPlane(_camUp, fwd);
            if (up.sqrMagnitude < 1e-4f) up = _view * Vector3.up;
            return Quaternion.LookRotation(fwd, up);
        }

        private static void SendInput()
        {
            Vector3 aim = _view * Vector3.forward; // mouse aim: the frame's forward, never the Alt look offset
            _seq++;
            NetworkClient.Send(new PilotInputMessage
            {
                CraftNetId = _craftId,
                Seq = _seq,
                Aim = aim,
                Up = _up,
                Throttle = (byte)Mathf.RoundToInt(_throttle * 255f),
                Flags = (byte)((_afterburner ? 1 : 0)
                             | (!_menuOpen && Input.GetMouseButton(0) ? 2 : 0)
                             | (_gunsArmed ? 4 : 0)),
                Keys = (byte)_keysHeld,
            }, Channels.Unreliable);
        }

        // Direction X / C pick along (Wit 2026-12-18): the mouse aim normally; while Alt free-look is held, the screen
        // centre of the camera. The server measures the pick cone from the CRAFT, and the camera sits above and behind
        // it, so we send craft -> (point far along the camera's centre line), the same 2000-unit trick as the HUD
        // markers. That keeps the pick on what is under the screen centre at any normal range.
        private static Vector3 PickDirection()
        {
            Vector3 aim = _view * Vector3.forward;
            if (!_freeLook || _craft == null) return aim;
            ImprovedOrbitCamera cam = Camera();
            Transform t = cam != null ? cam.transform : null;
            UnityEngine.Camera main = Game.UI.BaseHUDMarker.MainCamera;
            if (main != null) t = main.transform;
            if (t == null) return aim;
            Vector3 dir = t.position + t.forward * 2000f - _craft.transform.position;
            return dir.sqrMagnitude > 1e-4f ? dir.normalized : aim;
        }

        private static void SendCommand(CraftPilotServer.Command command, string[] missileTypes)
        {
            bool pick = command == CraftPilotServer.Command.Lock || command == CraftPilotServer.Command.TurretLock;
            NetworkClient.Send(new PilotCommandMessage
            {
                CraftNetId = _craftId,
                Command = (byte)command,
                Aim = pick ? PickDirection() : _view * Vector3.forward,
                MissileTypes = missileTypes,
            }, Channels.Reliable);
        }

        internal static void OnFeedback(PilotFeedbackMessage msg)
        {
            if (!_active || msg.CraftNetId != _craftId) return;
            switch ((CraftPilotServer.Feedback)msg.Code)
            {
                case CraftPilotServer.Feedback.Locked: Notice("$ANDRAKE_CRAFTPILOT_F_LOCKED|Target locked.|"); break;
                case CraftPilotServer.Feedback.Unlocked: Notice("$ANDRAKE_CRAFTPILOT_F_UNLOCKED|Lock released.|"); break;
                case CraftPilotServer.Feedback.NothingToLock: Notice("$ANDRAKE_CRAFTPILOT_F_NOTHING|No enemy track near the aim.|"); break;
                case CraftPilotServer.Feedback.Fired: Notice("$ANDRAKE_CRAFTPILOT_F_FIRED|Missile away.|"); break;
                case CraftPilotServer.Feedback.NoLock: Notice("$ANDRAKE_CRAFTPILOT_F_NOLOCK|No target locked (X).|"); break;
                case CraftPilotServer.Feedback.OutOfRange: Notice("$ANDRAKE_CRAFTPILOT_F_RANGE|Target out of missile range.|"); break;
                case CraftPilotServer.Feedback.NotReady: Notice("$ANDRAKE_CRAFTPILOT_F_NOTREADY|Launcher not ready.|"); break;
                case CraftPilotServer.Feedback.CommandLimit: Notice("$ANDRAKE_CRAFTPILOT_F_CMDLIMIT|Guidance busy with another missile.|"); break;
                case CraftPilotServer.Feedback.NoGroups: Notice("$ANDRAKE_CRAFTPILOT_F_NOGROUPS|No missile group enabled (2..9).|"); break;
                case CraftPilotServer.Feedback.TurretLocked:
                    _turretLockId = msg.TrackId;
                    Notice("$ANDRAKE_CRAFTPILOT_F_TLOCKED|TurretLock set.|");
                    break;
                case CraftPilotServer.Feedback.TurretUnlocked:
                    _turretLockId = 0;
                    Notice("$ANDRAKE_CRAFTPILOT_F_TUNLOCKED|TurretLock released.|");
                    break;
                case CraftPilotServer.Feedback.NoTurretPD:
                    _turretLockId = 0;
                    Notice("$ANDRAKE_CRAFTPILOT_F_NOTURRETPD|No BaltazarPD turrets on this craft.|");
                    break;
                default: Notice("$ANDRAKE_CRAFTPILOT_F_NOMISSILES|No missiles left in the enabled groups.|"); break;
            }
        }

        private static ImprovedOrbitCamera Camera()
        {
            SkirmishGameManager gm = SkirmishGameManager.Instance;
            return gm != null ? gm.CameraRig : null;
        }

        // ------------------------------------------------------------------ test HUD

        private static void Notice(string tokenText)
        {
            _notice = LocalizationCore.Localize(tokenText);
            _noticeUntil = Time.unscaledTime + 3f;
        }

        private static string ReasonText(CraftPilotServer.Reason reason)
        {
            switch (reason)
            {
                case CraftPilotServer.Reason.NotFound: return "$ANDRAKE_CRAFTPILOT_R_NOTFOUND|Craft not found.|";
                case CraftPilotServer.Reason.NotOwner: return "$ANDRAKE_CRAFTPILOT_R_NOTOWNER|You don't command this flight.|";
                case CraftPilotServer.Reason.NotFighter: return "$ANDRAKE_CRAFTPILOT_R_NOTFIGHTER|Only fighters can be piloted in this test.|";
                case CraftPilotServer.Reason.NotLead: return "$ANDRAKE_CRAFTPILOT_R_NOTLEAD|Only the flight lead can be piloted.|";
                case CraftPilotServer.Reason.NotFlying: return "$ANDRAKE_CRAFTPILOT_R_NOTFLYING|The craft is not flying.|";
                case CraftPilotServer.Reason.TakenByOther: return "$ANDRAKE_CRAFTPILOT_R_TAKEN|Someone else is flying it.|";
                case CraftPilotServer.Reason.CraftLost: return "$ANDRAKE_CRAFTPILOT_R_LOST|Craft lost.|";
                case CraftPilotServer.Reason.NoInput: return "$ANDRAKE_CRAFTPILOT_R_NOINPUT|Control lost (no input).|";
                case CraftPilotServer.Reason.Disconnected: return "$ANDRAKE_CRAFTPILOT_R_DISCONNECTED|Disconnected.|";
                case CraftPilotServer.Reason.GameOver: return "$ANDRAKE_CRAFTPILOT_R_GAMEOVER|The match is over.|";
                case CraftPilotServer.Reason.ReturningToBase: return "$ANDRAKE_CRAFTPILOT_R_RTB|The flight is returning to base.|";
                case CraftPilotServer.Reason.NewtonianUnavailable: return "$ANDRAKE_CRAFTPILOT_R_NEWTONIAN|Newtonian flight could not be taken over (see the log).|";
                default: return "$ANDRAKE_CRAFTPILOT_R_RELEASED|Control released.|";
            }
        }

        internal static void OnGUI()
        {
            string line = null;
            if (_active && _craft != null)
            {
                BaseCraftMovement m = _craft.Movement;
                float speed = m != null ? m.Velocity.magnitude * 10f : 0f; // 1 game unit = 10 m
                if (_newtonian)
                {
                    string act = (_keysHeld & CraftPilotServer.NewtonKeys.Brake) != 0 ? LocalizationCore.Localize("$ANDRAKE_CRAFTPILOT_BRAKE|  BRAKE|")
                        : (_keysHeld & CraftPilotServer.NewtonKeys.Burn) != 0 ? LocalizationCore.Localize("$ANDRAKE_CRAFTPILOT_BURN|  BURN|") : "";
                    line = LocalizationCore.Localize("$ANDRAKE_CRAFTPILOT_HUD_N|PILOT TEST  NEWTONIAN{act}{hb}   speed {spd} / {cap} m/s   [F7] exit|",
                        ("act", act), ("spd", Mathf.RoundToInt(speed)), ("cap", Mathf.RoundToInt(m != null ? m.MaxSpeed * 10f : 0f)),
                        ("hb", _afterburner ? "  HBRN" : ""));
                }
                else
                    line = LocalizationCore.Localize("$ANDRAKE_CRAFTPILOT_HUD|PILOT TEST   throttle {thr}%{hb}   speed {spd} m/s   [F7] exit|",
                        ("thr", Mathf.RoundToInt(_throttle * 100f)), ("spd", Mathf.RoundToInt(speed)),
                        ("hb", _afterburner ? "  HBRN" : ""));
            }
            if (_notice != null && Time.unscaledTime < _noticeUntil)
                line = line == null ? _notice : line + "\n" + _notice;
            if (line == null) { if (_active && _craft != null) DrawAimMarkers(); return; }

            if (_active && _craft != null) DrawAimMarkers();
            var style = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.LowerCenter, fontSize = 16 };
            GUI.Label(new Rect(0f, Screen.height - 220f, Screen.width, 60f), line, style);
        }

        // TEST markers (IMGUI text, not the real HUD): aim circle at the aim point, cross at where the nose points.
        private static void DrawAimMarkers()
        {
            UnityEngine.Camera c = Game.UI.BaseHUDMarker.MainCamera;
            if (c == null) return;
            Vector3 origin = _craft.transform.position;
            var style = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontSize = 28 };
            style.normal.textColor = new Color(0.25f, 0.85f, 0.2f, 0.9f);
            DrawAt(c, origin + (_view * Vector3.forward) * 2000f, "O", style); // aim circle
            DrawAt(c, origin + _craft.transform.forward * 2000f, "+", style);   // nose
            if (_freeLook)
            {
                // Alt free-look: X / C pick at the screen centre, so mark it.
                var pickStyle = new GUIStyle(style) { fontSize = 20 };
                pickStyle.normal.textColor = new Color(1f, 1f, 1f, 0.8f);
                GUI.Label(new Rect(Screen.width / 2f - 20f, Screen.height / 2f - 20f, 40f, 40f), "( )", pickStyle);
            }

            // Newtonian: where the craft is actually going (prograde) and coming from (retrograde).
            BaseCraftMovement mv = _craft.Movement;
            if (_newtonian && mv != null && mv.Velocity.sqrMagnitude > 0.01f)
            {
                var velStyle = new GUIStyle(style) { fontSize = 22 };
                velStyle.normal.textColor = new Color(0.3f, 0.8f, 1f, 0.9f);
                Vector3 dir = mv.Velocity.normalized;
                DrawAt(c, origin + dir * 2000f, "-o-", velStyle, 60f);
                DrawAt(c, origin - dir * 2000f, "x", velStyle);
            }

            // Locked target: vanilla attack target (synced to every peer by vanilla RPC), with its range. Drawn on the
            // track's TruePosition like vanilla's square (and its RNG text); the gun lead below stays on KnownPosition,
            // which is what vanilla weapons aim at.
            Game.Sensors.ITrack t = _craft.AttackTarget;
            if (t != null && t.IsValid)
            {
                var lockStyle = new GUIStyle(style) { fontSize = 22 };
                lockStyle.normal.textColor = new Color(0.95f, 0.2f, 0.15f, 0.95f);
                float rng = Vector3.Distance(origin, t.TruePosition) * 10f; // 1 game unit = 10 m
                DrawAt(c, t.TruePosition, "[  ]", lockStyle, 80f);
                Vector3 sp = c.WorldToScreenPoint(t.TruePosition);
                if (sp.z > 0f)
                    GUI.Label(new Rect(sp.x - 80f, Screen.height - sp.y + 18f, 160f, 24f),
                        LocalizationCore.Localize("$ANDRAKE_CRAFTPILOT_LOCK|LOCK {rng} km|", ("rng", (rng / 1000f).ToString("0.0"))), lockStyle);

                if (_gunsArmed) DrawGunLead(c, t, origin, style);
            }

            // TurretLock (C): the server sends its track ID; resolved in the flight's sensor picture like vanilla's
            // client resolves attack targets (SpacecraftGroup.GetSensorTrack).
            if (_turretLockId != 0)
            {
                SpacecraftGroup g = _craft.Group;
                Game.Sensors.ITrack tl = g != null ? g.GetSensorTrack(new Game.Sensors.TrackIdentifier(_turretLockId)) : null;
                if (tl != null && tl.IsValid)
                {
                    var tlStyle = new GUIStyle(style) { fontSize = 22 };
                    tlStyle.normal.textColor = new Color(1f, 0.55f, 0.1f, 0.95f);
                    float rng = Vector3.Distance(origin, tl.TruePosition) * 10f; // 1 game unit = 10 m
                    DrawAt(c, tl.TruePosition, "(    )", tlStyle, 90f);
                    Vector3 sp = c.WorldToScreenPoint(tl.TruePosition);
                    if (sp.z > 0f)
                        GUI.Label(new Rect(sp.x - 90f, Screen.height - sp.y - 44f, 180f, 24f),
                            LocalizationCore.Localize("$ANDRAKE_CRAFTPILOT_TLOCK|TurretLock {rng} km|", ("rng", (rng / 1000f).ToString("0.0"))), tlStyle);
                }
            }
        }

        // Gun lead (Wit 2026-12-18): where to put the nose cross so the fixed guns hit the locked target. Same maths as
        // vanilla RuntimeCraftAmmoWeapon.AimCheck: Utility.MathHelpers.EstimateLeadPosition(shot pos, ammo FlightSpeed,
        // target KnownPosition, target AbsoluteVelocity, zero accel, out time, track Age). Shot from the craft centre
        // (vanilla shifts its muzzle-based PIP back to the centre with _muzzleAimOffset). One marker per ammo speed.
        private static readonly System.Collections.Generic.List<float> _leadSpeeds = new System.Collections.Generic.List<float>();

        private static void DrawGunLead(UnityEngine.Camera c, Game.Sensors.ITrack t, Vector3 origin, GUIStyle style)
        {
            _leadSpeeds.Clear();
            foreach (ICraftWeapon w in _craft.Weapons)
            {
                if (w == null || w.Category != CraftWeaponCategory.Gun || w.AmmoAvailable == 0u) continue;
                if (CraftPilotAccess.IsTurret(w)) continue; // turrets aim themselves (BaltazarPD / vanilla)
                Munitions.IMunition ammo = w.CurrentAmmoType;
                if (ammo == null || ammo.FlightSpeed <= 0f) continue;
                bool seen = false;
                foreach (float v in _leadSpeeds) if (Mathf.Abs(v - ammo.FlightSpeed) < 1f) { seen = true; break; }
                if (!seen) _leadSpeeds.Add(ammo.FlightSpeed);
            }
            if (_leadSpeeds.Count == 0) return;
            var leadStyle = new GUIStyle(style) { fontSize = 24 };
            leadStyle.normal.textColor = new Color(1f, 0.85f, 0.2f, 0.95f);
            foreach (float speed in _leadSpeeds)
            {
                Vector3 pip = global::Utility.MathHelpers.EstimateLeadPosition(origin, speed, t.KnownPosition, t.AbsoluteVelocity,
                    Vector3.zero, out float _, t.Age);
                DrawAt(c, pip, "<>", leadStyle);
                // Gun cross AT THE LEAD'S RANGE: the camera sits above the guns, so the far nose cross (drawn at
                // 2000 units = effectively infinity) is off the gun line by parallax at combat ranges. This cross is
                // the nose line at the distance the bullets travel to the lead point: put it on the <> to hit.
                float d = Vector3.Distance(origin, pip);
                DrawAt(c, origin + _craft.transform.forward * d, "+", leadStyle);
            }
        }

        private static void DrawAt(UnityEngine.Camera c, Vector3 world, string text, GUIStyle style, float size = 40f)
        {
            Vector3 sp = c.WorldToScreenPoint(world);
            if (sp.z <= 0f) return;
            GUI.Label(new Rect(sp.x - size / 2f, Screen.height - sp.y - size / 2f, size, size), text, style);
        }
    }
}
