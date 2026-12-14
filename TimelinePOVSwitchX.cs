using Frame = Timeline.Keyframe;
using System.Text;
using System;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using KKAPI.Utilities;
using RuntimeUnityEditor.Core.Utils;
using Studio;
using System.Collections.Generic;
using System.Globalization;
using System.Xml;
using Timeline;
using UnityEngine;
using UnityEngine.UI;

namespace TimelinePOVSwitchX
{
    [BepInPlugin(
        "com.Alice317.TimelinePOVSwitchX",
        "TimelinePOVSwitchX",
        "1.3.0"
    )]
    [BepInProcess("CharaStudio")]
    [DefaultExecutionOrder(32000)]
    public partial class TimelinePOVSwitchX : BaseUnityPlugin
    {
        // Camera-capture locks remain active until the next POV Switch event.
        // Direction and position are independent.
        private static bool forceCapturedCameraDirection = false;
        private static Quaternion forcedCameraRotation = Quaternion.identity;

        private static bool forceCapturedCameraPosition = false;
        private static Vector3 forcedCameraPosition = Vector3.zero;

        // Head Follow Camera is a render-time override only.
        // We restore the animated head rotation immediately after the camera
        // renders so PerspectiveX never uses our override as next frame's
        // head pose / camera anchor.
        private static bool headFollowCameraActive = false;
        private static ChaControl headFollowCharacter = null;
        private static Transform headFollowBone = null;
        // Head Follow never writes p_cf_head_bone anymore.  A private pivot is
        // inserted below it and only that pivot is rotated, so Timeline/Animator
        // remains the sole writer of the original character animation hierarchy.
        private static Transform headFollowPivot = null;
        private static readonly List<Transform> headFollowPivotChildren = new List<Transform>();
        // Head Follow has exactly one authoritative pivot write per Unity frame.
        private static int headFollowLastAppliedFrame = -1;
        private static float headFollowYawLimit = 50f;
        private static float headFollowPitchLimit = 35f;

        // Prevent our EnablePov/DisablePov Harmony hooks from reacting to
        // PerspectiveX calls that TimelinePOVSwitchX itself intentionally makes.
        private static bool timelineCallingPerspectiveXLifecycle = false;

        private static TimelinePOVSwitchX pluginInstance;
        private static Timeline.Timeline _timeline;

        private static bool timelinePlaying = false;
        private static bool timelinePaused = false;
        private static float previousPlaybackTime = -1f;

        // Persistent PerspectiveX recovery backup.
        // This does NOT store or restore povEnabled.

        private static readonly string perspectiveXBackupPath =
            System.IO.Path.Combine(
                BepInEx.Paths.ConfigPath,
                "TimelinePOVSwitch.Backup.cfg"
            );

        private static Dropdown povDropdown;
        private static Text timelineValueText;
        private static Text timelineTooltip;

        private static bool updatingDropdown;

        // Separate draggable settings window for the selected POV keyframe.
        private Rect povSettingsWindowRect =
            new Rect(500f, 200f, 350f, 620f);
        private Vector2 povSettingsScrollPosition = Vector2.zero;

        // GUI.Window + GUI.DragWindow handle movement; OnGUI stores the
        // Rect returned by GUI.Window so the dragged position persists.

        private bool viewModeMenuOpen = false;
        private bool mirrorModeMenuOpen = false;

        // Studio toolbar button that creates a normal, permanent mirror.
        // Unlike Timeline mirrors, this one is never tracked or auto-deleted.
        private static Button permanentMirrorToolbarButton;
        private static Sprite embeddedToolbarBackgroundSprite;

        // Appears in BepInEx Configuration Manager (F1).
        // This is the master switch for ALL mirror-related features.
        private ConfigEntry<bool> enableMirrorFunction;
        private ConfigEntry<float> cameraTransitionDuration;

        // Mirror availability is checked against the actual
        // Az.Studio.PlanarReflection item loaded into Studio.
        private static bool mirrorModDetected = false;
        private static int lastMirrorAvailabilityCheckFrame = -1000;

        // The Studio toolbar is populated by multiple plugins during startup.
        // We wait until its button layout has stopped changing before placing
        // MIR/ROR, otherwise it can be placed above REC on first launch and
        // below it after toggling the setting.
        private static int toolbarStableFrames = 0;
        private static string lastToolbarLayoutSignature = "";
        private const int TOOLBAR_STABLE_FRAMES_REQUIRED = 15;

        // empty_icon.png embedded directly into this source file.
        // After compilation, no loose PNG is required.
        private const string EMBEDDED_TOOLBAR_BACKGROUND_BASE64 =
            "iVBORw0KGgoAAAANSUhEUgAAACAAAAAgCAIAAAD8GO2jAAAAw0lEQVR4nO2VQQ6EIAxFC3bDWhaewbt6UE9Aomk7EUcnY5whcfybCW9HgP7+FlIehiGlRBhCCJxSGscRJNB1HVsGJGBmnsD4KlCiChSpAkWYiFSVYLCIzPMMii4ii8A0TUABVcU5UFWsA1VdHMBLJCIuc1dcyxNsHWXLM90X+wnn3Kcx53Iep7vrrcNd/pLCtS17P4D6yW4r+LmD37HNx9PBjR0+8GoyYfCguH8kwLjqU24tN03jPfA3cIyx73uQQNu2DyzdfRxARLbUAAAAAElFTkSuQmCC";

        // Persistent text buffers for the Custom numeric input boxes.
        // Without these, OnGUI would recreate the text every frame and
        // make decimal / multi-digit typing difficult.
        private Timeline.Keyframe customInputKeyframe = null;
        private string fovInput = "";
        private string headSwayInput = "";
        private string pitchLimitInput = "";
        private string positionSmoothingInput = "";
        private string forwardOffsetInput = "";
        private string nearClipInput = "";
        private string upOffsetInput = "";

        // Dropdown index -> actual Studio scene object ID
        private static List<int> povCharacterIds =
            new List<int>();


        // Temporary mirror created by a POV keyframe.
        private static OCIItem activePovMirror;
        private static bool activePovMirrorDynamic = true;

        // Static mirrors still get a few LateUpdate placements after the
        // keyframe fires so PerspectiveX has time to finish moving its camera.
        // After this reaches 0, the mirror becomes fully user-movable.
        private static int activePovMirrorSettleFrames = 0;

        private static bool mirrorTransformDebugLogged = false;

        private const float POV_MIRROR_DISTANCE = 0.45f;

        // Exact Studio item IDs for:
        // Az.Studio.PlanarReflection -> Planar Reflection Unlit
        private const int POV_MIRROR_GROUP = 119911;
        private const int POV_MIRROR_CATEGORY = 119911003;
        private const int POV_MIRROR_ITEM = 1;

        private static bool IsMirrorModDetected()
        {
            if (mirrorModDetected)
                return true;

            // Avoid doing the runtime item lookup every single frame while
            // Studio is still loading, or when the mirror mod is not installed.
            if (
                Time.frameCount -
                lastMirrorAvailabilityCheckFrame <
                60
            )
            {
                return false;
            }

            lastMirrorAvailabilityCheckFrame =
                Time.frameCount;

            mirrorModDetected =
                ResolveRuntimeMirrorItemId() >= 0;

            return mirrorModDetected;
        }


        private static bool IsMirrorFunctionAvailable()
        {
            if (
                pluginInstance == null ||
                pluginInstance.enableMirrorFunction == null ||
                !pluginInstance.enableMirrorFunction.Value
            )
            {
                return false;
            }

            return IsMirrorModDetected();
        }



        private void Start()
        {
            pluginInstance = this;

            enableMirrorFunction =
                Config.Bind(
                    "Mirror",
                    "Enable Mirror Function",
                    true,
                    "Enable Timeline mirror controls and the MIR/ROR toolbar button. Requires Az.Studio.PlanarReflection."
                );

            cameraTransitionDuration =
                Config.Bind(
                    "Camera Transition",
                    "Transition Duration (Seconds)",
                    0.4f,
                    "Duration in seconds for smooth camera blending when switching camera locks. Set to 0 for instant cut."
                );



            // If the previous game session crashed while Timeline owned
            // PerspectiveX settings, Pending=true remains in the backup CFG.
            // Restore those values now. POV enabled/disabled is untouched.
            RestorePerspectiveXBackupIfPending();


            if (
                !TimelineCompatibility.IsTimelineAvailable()
            )
            {

                return;
            }


            TimelineCompatibility.AddInterpolableModelStatic<string, string>(
                "TimelinePOVSwitchX",
                "POVSwitch",
                "",
                "POV Switch",

                null,
                null,

                IsCompatible,
                GetValue,

                ReadPovValueFromXml,
                WritePovValueToXml,

                null,
                null,

                null,

                false,

                null,
                null
            );


            _timeline =
                Singleton<Timeline.Timeline>.Instance;


            Harmony harmony =
                new Harmony(
                    "com.Alice317.TimelinePOVSwitchX"
                );

            harmony.PatchAll(
                typeof(TimelinePOVSwitchX)
            );

            // PerspectiveX writes its final POV transform in OnCameraPreCull,
            // which happens after ordinary LateUpdate. Patch that exact method
            // so our optional camera locks get the final word before rendering.
            Camera.onPostRender += RestoreMovementCamera;
            Camera.onPreCull += OnCameraPreCullTransitionFallback;
            TryPatchPerspectiveXCameraPreCull(
                harmony
            );

            // Also observe PerspectiveX's real POV lifecycle. This is additive:
            // the existing camera/render patch remains unchanged.
            TryPatchPerspectiveXLifecycle(
                harmony
            );

        }



        private void OnDestroy()
        {
            Camera.onPostRender -= RestoreMovementCamera;
            Camera.onPreCull -= OnCameraPreCullTransitionFallback;
            ResetMovement();
            permanentMirrorToolbarButton =
                null;

            DeleteActivePovMirror();

            forceCapturedCameraDirection = false;
            forceCapturedCameraPosition = false;


            RestoreHeadFollowRotation();
            ClearHeadFollowCamera();

            // Normal plugin/game shutdown: restore if possible.
            // A hard crash will skip this, and startup recovery handles it.
            RestorePerspectiveXBackupIfPending();
        }



        // =========================================================
        // UPDATE
        // =========================================================
        // Automated frame movement
        private const string MovementTag = "move1:";
        private const float MinNearClip = 0.001f;
        private const float MaxNearClip = 0.1f;
        private const int MaxSamples = 18001;

        private struct CameraPose
        {
            public Vector3 position;
            public Quaternion rotation;

            public CameraPose(Transform transform)
            {
                position = transform.position;
                rotation = transform.rotation;
            }

            public static CameraPose Blend(CameraPose a, CameraPose b, float t)
            {
                CameraPose result;
                result.position = Vector3.Lerp(a.position, b.position, t);
                result.rotation = Quaternion.Slerp(a.rotation, b.rotation, t);
                return result;
            }

            public override string ToString()
            {
                return string.Join(",", new string[] { FloatText(position.x), FloatText(position.y),
                    FloatText(position.z), FloatText(rotation.x), FloatText(rotation.y),
                    FloatText(rotation.z), FloatText(rotation.w) });
            }

            public static bool TryRead(string text, out CameraPose pose)
            {
                pose = new CameraPose();
                string[] parts = text.Split(',');
                float[] n = new float[7];
                if (parts.Length != n.Length) return false;
                for (int i = 0; i < n.Length; ++i)
                    if (!ReadNumber(parts[i], out n[i])) return false;
                Quaternion q = new Quaternion(n[3], n[4], n[5], n[6]);
                float length = Mathf.Sqrt(Quaternion.Dot(q, q));
                if (length < 0.0001f || float.IsInfinity(length)) return false;
                pose.position = new Vector3(n[0], n[1], n[2]);
                pose.rotation = new Quaternion(q.x / length, q.y / length, q.z / length, q.w / length);
                return true;
            }
        }

        // The eye midpoint supplies translation; the animated head supplies
        // orientation independently of where either eyeball is looking.
        private static bool EyeBasis(ChaControl character, out CameraPose basis)
        {
            basis = new CameraPose();
            if (!TryGetHeadFollowEyeMidpoint(character, out basis.position)) return false;
            basis.rotation = character.objHeadBone.transform.rotation;
            if (headFollowCameraActive && headFollowCharacter == character &&
                headFollowPivot != null && headFollowBone != null)
                basis.rotation = headFollowPivot.rotation *
                    Quaternion.Inverse(headFollowBone.rotation) * basis.rotation;
            return true;
        }

        private static CameraPose RelativeToEyes(CameraPose world, CameraPose eyes)
        {
            Quaternion inverse = Quaternion.Inverse(eyes.rotation);
            world.position = inverse * (world.position - eyes.position);
            world.rotation = inverse * world.rotation;
            return world;
        }

        private static CameraPose AtEyes(CameraPose local, CameraPose eyes)
        {
            local.position = eyes.position + eyes.rotation * local.position;
            local.rotation = eyes.rotation * local.rotation;
            return local;
        }

        private static CameraPose LegacyLook(CameraPose world, Quaternion firstLook)
        {
            world.position = Vector3.zero;
            world.rotation = Quaternion.Inverse(firstLook) * world.rotation;
            return world;
        }

        private struct Sample
        {
            public float time;
            public CameraPose pose;

            public Sample(float time, CameraPose pose)
            {
                this.time = time;
                this.pose = pose;
            }
        }

        private sealed class Movement
        {
            public bool recordEnabled;
            public bool eyeTake;
            // Time of the frame this movement ends at. Negative = legacy tag, ends at the next frame.
            public float endTime = -1f;
            public List<Sample> take = new List<Sample>();

            public void Save(Frame frame)
            {
                StringBuilder tag = new StringBuilder(MovementTag);
                // Retain the original header shape so existing recordings round-trip.
                tag.Append(recordEnabled ? "2" : "0").Append(":1:1:0:1");
                if (eyeTake) tag.Append(":eyes");
                if (endTime >= 0f) tag.Append(":end").Append(FloatText(endTime));
                foreach (Sample s in take)
                    tag.Append(';').Append(FloatText(s.time)).Append(',').Append(s.pose);
                SetMovementTag(frame, MovementTag, tag.ToString());
            }

            public Movement(string value)
            {
                foreach (string part in (value ?? "").Split('|'))
                {
                    CameraPose pose;
                    if (!part.StartsWith(MovementTag)) continue;
                    string[] rows = part.Substring(MovementTag.Length).Split(';');
                    string[] h = rows[0].Split(':');
                    if (h.Length < 5) continue;
                    bool known = true;
                    for (int k = 5; k < h.Length; ++k)
                    {
                        float e;
                        if (h[k] == "eyes") eyeTake = true;
                        else if (h[k].StartsWith("end") && ReadNumber(h[k].Substring(3), out e)) endTime = e;
                        else known = false;
                    }
                    if (!known) { eyeTake = false; endTime = -1f; continue; }
                    recordEnabled = h[0] == "2";
                    if (rows.Length > MaxSamples + 1) continue;
                    for (int i = 1; i < rows.Length; ++i)
                    {
                        int comma = rows[i].IndexOf(',');
                        float t;
                        if (comma < 0 || !ReadNumber(rows[i].Substring(0, comma), out t) ||
                            t < 0f || t > 1f || (i > 1 && t <= take[take.Count - 1].time) ||
                            !CameraPose.TryRead(rows[i].Substring(comma + 1), out pose))
                        {
                            take.Clear();
                            break;
                        }
                        take.Add(new Sample(t, pose));
                    }
                }
            }

            public CameraPose SampleTake(float t)
            {
                int low = 0, high = take.Count - 1;
                while (high - low > 1)
                {
                    int mid = low + (high - low) / 2;
                    if (take[mid].time <= t) low = mid;
                    else high = mid;
                }
                Sample a = take[low], b = take[high];
                return CameraPose.Blend(a.pose, b.pose, Mathf.InverseLerp(a.time, b.time, t));
            }
        }

        // Frames are owned by Timeline. Only retain the few payloads currently
        // needed by the editor and renderer, including during long recordings.
        private static readonly Dictionary<string, Movement> movementCache = new Dictionary<string, Movement>();
        private static Movement ReadMovement(Frame frame)
        {
            string value = frame.value as string ?? "";
            Movement result;
            if (!movementCache.TryGetValue(value, out result))
            {
                if (movementCache.Count >= 64) movementCache.Clear();
                movementCache[value] = result = new Movement(value);
            }
            return result;
        }

        private static bool ReadNumber(string text, out float value)
        {
            return float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
                && !float.IsNaN(value) && !float.IsInfinity(value);
        }

        private static void SetMovementTag(Frame frame, string prefix, string tag)
        {
            string[] parts = ((string)frame.value).Split('|');
            int index = Array.FindIndex(parts, p => p.StartsWith(prefix));
            if (index >= 0) parts[index] = tag;
            frame.value = string.Join("|", parts) + (index < 0 ? "|" + tag : "");
        }

        private static void PreserveMovementTags(Frame frame, string[] oldParts)
        {
            foreach (string part in oldParts)
                if (part.StartsWith(MovementTag))
                    frame.value += "|" + part;
        }

        private static Frame recordingFrom, recordingTo;
        private static float recordStart, recordEnd, lastRecordTime;
        private static readonly List<Sample> pendingSamples = new List<Sample>();
        private static string recordStatus = "";
        private static CameraPose? playbackPose;
        private static Frame playbackFrom;
        private static ChaControl movementCharacter;

        private static List<Interpolable> MovementTracks()
        {
            List<Interpolable> result = new List<Interpolable>();
            if (_timeline == null) _timeline = Singleton<Timeline.Timeline>.Instance;
            if (_timeline == null) return result;
            var tracks = (Dictionary<int, Interpolable>)_timeline.GetPrivate("_interpolables");
            foreach (Interpolable track in tracks.Values)
                if (track.enabled && track.id == "POVSwitch") result.Add(track);
            return result;
        }

        private static bool HasMovementAt(float time)
        {
            foreach (Interpolable track in MovementTracks())
            {
                Frame from; Movement m; float start, end;
                if (FindActiveMovement(track, time, false, out from, out m, out start, out end))
                    return true;
            }
            return false;
        }

        // Finds the enabled movement whose span [start, end) contains `now`.
        // Spans on one track never overlap, so at most one qualifies.
        private static bool FindActiveMovement(Interpolable track, float now, bool needTake,
            out Frame from, out Movement m, out float start, out float end)
        {
            from = null; m = null; start = end = 0f;
            foreach (KeyValuePair<float, Frame> entry in track.keyframes)
            {
                if (entry.Key > now) break;
                string v = entry.Value.value as string;
                if (v == null || v.IndexOf(MovementTag, StringComparison.Ordinal) < 0 || v.StartsWith("-1|"))
                    continue;
                Movement candidate = ReadMovement(entry.Value);
                if (!candidate.recordEnabled || (needTake && candidate.take.Count < 2)) continue;
                Frame to; float s, e;
                if (!ResolveEnd(entry.Value, candidate, out to, out s, out e) || e <= now) continue;
                from = entry.Value; m = candidate; start = s; end = e;
            }
            return from != null;
        }

        private static bool KeyOf(Frame frame, out float time)
        {
            time = 0f;
            if (frame == null || frame.parent == null) return false;
            foreach (KeyValuePair<float, Frame> entry in frame.parent.keyframes)
                if (entry.Value == frame) { time = entry.Key; return true; }
            return false;
        }

        // The end frame of a movement: the stored target, or the next frame for legacy tags.
        private static bool ResolveEnd(Frame from, Movement m, out Frame to, out float start, out float end)
        {
            to = null; end = 0f;
            if (!KeyOf(from, out start)) return false;
            if (m.endTime < 0f) return NextFrame(from, out to, out start, out end);
            foreach (KeyValuePair<float, Frame> entry in from.parent.keyframes)
                if (entry.Key > start && Mathf.Abs(entry.Key - m.endTime) < 0.001f)
                {
                    to = entry.Value; end = entry.Key;
                    return true;
                }
            return false;
        }

        private static string FormatTime(float t)
        {
            int minutes = (int)(t / 60f);
            return minutes + ":" + (t - minutes * 60f).ToString("00.00", CultureInfo.InvariantCulture);
        }

        private static string FrameLabel(Frame frame, float time)
        {
            string who = "POV";
            try
            {
                string value = frame.value as string;
                int id;
                if (!string.IsNullOrEmpty(value) && int.TryParse(value.Split('|')[0], out id))
                {
                    ObjectCtrlInfo obj;
                    if (id < 0) who = "POV off";
                    else if (Studio.Studio.Instance.dicObjectCtrl.TryGetValue(id, out obj) && obj is OCIChar &&
                        obj.treeNodeObject != null)
                        who = obj.treeNodeObject.textName;
                    else who = "Character " + id;
                }
            }
            catch { }
            return FormatTime(time) + "  " + who;
        }

        // Movements may touch at a frame (1->2, 2->3) but never overlap (1->4 blocks 2->3).
        private static bool FindConflict(Frame from, float start, float end, out string message)
        {
            message = "";
            foreach (KeyValuePair<float, Frame> entry in from.parent.keyframes)
            {
                Frame other = entry.Value;
                string v = other.value as string;
                if (other == from || v == null || v.IndexOf(MovementTag, StringComparison.Ordinal) < 0) continue;
                Movement om = ReadMovement(other);
                if (!om.recordEnabled) continue;
                Frame otherTo; float os, oe;
                if (!ResolveEnd(other, om, out otherTo, out os, out oe)) continue;
                if (os < end - 0.0005f && start < oe - 0.0005f)
                {
                    message = "Busy: " + FrameLabel(other, os) + "  ->  " + FrameLabel(otherTo, oe) +
                        " already uses this part of the timeline.";
                    return true;
                }
            }
            return false;
        }

        private static void CancelTake(string message)
        {
            if (recordingFrom != null) recordStatus = message;
            recordingFrom = recordingTo = null;
            pendingSamples.Clear();
        }

        [HarmonyPatch(typeof(Timeline.Timeline), "SeekPlaybackTime")]
        [HarmonyPrefix]
        private static void OnMovementSeek()
        {
            if (timelinePlaying) CancelTake("Take cancelled because the playhead moved.");
        }

        private static void ResetMovement()
        {
            RestoreMovementCamera(movementRenderCamera);
            movementCharacter = null;
            playbackPose = null;
            CancelTake("Take cancelled.");
            movementCache.Clear();
        }

        // The POV Switch frame stores the scene id of the character it views through.
        private static ChaControl CharacterOfFrame(Frame frame)
        {
            try
            {
                string value = frame != null ? frame.value as string : null;
                int id;
                if (string.IsNullOrEmpty(value) || !int.TryParse(value.Split('|')[0], out id) || id < 0)
                    return null;
                ObjectCtrlInfo obj;
                if (!Studio.Studio.Instance.dicObjectCtrl.TryGetValue(id, out obj)) return null;
                OCIChar chara = obj as OCIChar;
                return chara != null ? chara.charInfo : null;
            }
            catch { return null; }
        }

        private static void AdvanceMovement(float now, bool looped, float duration)
        {
            if (recordingFrom != null &&
                (now >= recordEnd || (looped && recordEnd <= duration)))
            {
                if (pendingSamples.Count >= 2 && PairUnchanged() && recordingFrom.parent.enabled)
                {
                    // The destination may switch to another character on this tick.
                    // Use the last rendered pose before that cut.
                    pendingSamples.Add(new Sample(1f, pendingSamples[pendingSamples.Count - 1].pose));
                    Movement data = new Movement((string)recordingFrom.value);
                    data.take = pendingSamples;
                    data.endTime = recordEnd;
                    data.eyeTake = true;
                    data.Save(recordingFrom);
                    CancelTake("Take saved.");
                }
                else CancelTake("Take cancelled. Play through the whole interval.");
            }
            EvaluateMovement(now);
            movementCharacter = CharacterOfFrame(recordingFrom != null ? recordingFrom
                : playbackFrom != null ? playbackFrom : GetApplicablePovKeyframeAtTime(now));
        }

        private static void UpdateRecording(Camera camera, float now)
        {
            if (now < lastRecordTime || !recordingFrom.parent.enabled ||
                !PairUnchanged())
            {
                CancelTake("Take cancelled. The time or frame pair changed.");
                return;
            }
            lastRecordTime = now;
            if (now < recordStart) return;
            float t = Mathf.InverseLerp(recordStart, recordEnd, now);
            CameraPose basis;
            if (t >= 1f || !EyeBasis(movementCharacter, out basis)) return;
            CameraPose pose = RelativeToEyes(new CameraPose(camera.transform), basis);
            if (pendingSamples.Count == 0)
                pendingSamples.Add(new Sample(0f, pose));
            else if (t > pendingSamples[pendingSamples.Count - 1].time &&
                (t - pendingSamples[pendingSamples.Count - 1].time) * (recordEnd - recordStart)
                    >= Mathf.Max(1f / 30f, (recordEnd - recordStart) / (MaxSamples - 2)))
                pendingSamples.Add(new Sample(t, pose));
        }

        private static bool PairUnchanged()
        {
            var tracks = (Dictionary<int, Interpolable>)_timeline.GetPrivate("_interpolables");
            float start;
            if (!tracks.ContainsValue(recordingFrom.parent) || !KeyOf(recordingFrom, out start) ||
                start != recordStart)
                return false;
            foreach (KeyValuePair<float, Frame> entry in recordingFrom.parent.keyframes)
                if (entry.Value == recordingTo) return entry.Key == recordEnd;
            return false;
        }

        private static bool NextFrame(Frame from, out Frame next, out float start, out float end)
        {
            next = null;
            start = end = 0f;
            bool found = false;
            foreach (KeyValuePair<float, Frame> entry in from.parent.keyframes)
            {
                if (found)
                {
                    next = entry.Value;
                    end = entry.Key;
                    return true;
                }
                if (entry.Value == from)
                {
                    start = entry.Key;
                    found = true;
                }
            }
            return false;
        }

        private static void EvaluateMovement(float now)
        {
            playbackPose = null;
            playbackFrom = null;
            if (recordingFrom != null) return;
            foreach (Interpolable track in MovementTracks())
            {
                Frame from; Movement m; float start, end;
                if (FindActiveMovement(track, now, true, out from, out m, out start, out end))
                {
                    playbackFrom = from;
                    CameraPose sample = m.SampleTake(Mathf.InverseLerp(start, end, now));
                    playbackPose = m.eyeTake ? sample : LegacyLook(sample, m.take[0].pose.rotation);
                }
                return;
            }
        }

        private static Camera movementRenderCamera;
        private static CameraPose beforeMovementRender, appliedMovementRender;

        private static void RestoreMovementCamera(Camera camera)
        {
            if (camera == null || movementRenderCamera != camera) return;
            // PerspectiveX or another post-render callback may have already
            // restored its own pose. Only undo transforms we still own.
            if (camera.transform.position == appliedMovementRender.position)
                camera.transform.position = beforeMovementRender.position;
            if (camera.transform.rotation == appliedMovementRender.rotation)
                camera.transform.rotation = beforeMovementRender.rotation;
            movementRenderCamera = null;
        }

        // Not limited to once per frame: screenshot / video export plugins render the
        // main camera again within the same frame and that render needs the movement too.
        private static void RenderMovement(Camera camera)
        {
            if (camera == null || camera != Camera.main) return;
            if (!timelinePlaying || movementCharacter == null || camera == null || camera != Camera.main) return;
            if (recordingFrom != null)
            {
                UpdateRecording(camera, TimelineCompatibility.GetPlaybackTime());
                return;
            }
            if (!playbackPose.HasValue) return;
            CameraPose basis;
            if (!EyeBasis(movementCharacter, out basis)) return;
            CameraPose pose = AtEyes(playbackPose.Value, basis);
            beforeMovementRender = new CameraPose(camera.transform);
            appliedMovementRender = pose;
            movementRenderCamera = camera;
            camera.transform.position = pose.position;
            camera.transform.rotation = pose.rotation;
        }

        private static bool movementModeOpen, movementTargetOpen;
        private static Vector2 movementTargetScroll;
        private static Frame movementDrawnFrame;

        // Simple IMGUI dropdown: returns the (possibly new) selected index.
        private static int Dropdown(string[] options, int selected, ref bool open, ref Vector2 scroll)
        {
            string current = selected >= 0 && selected < options.Length ? options[selected] : "Select...";
            if (GUILayout.Button(current + (open ? "   ^" : "   v"))) open = !open;
            bool showList = open;
            int result = selected;
            if (showList)
            {
                bool scrolls = options.Length > 6;
                if (scrolls) scroll = GUILayout.BeginScrollView(scroll, GUILayout.Height(130f));
                else GUILayout.BeginVertical("box");
                for (int i = 0; i < options.Length; ++i)
                    if (GUILayout.Button((i == selected ? "* " : "   ") + options[i]))
                    {
                        result = i;
                        open = false;
                    }
                if (scrolls) GUILayout.EndScrollView();
                else GUILayout.EndVertical();
            }
            return result;
        }

        private static void SetMovementMode(Frame from, bool enable)
        {
            Movement n = new Movement((string)from.value);
            if (enable)
            {
                Frame to; float start, end;
                if (!ResolveEnd(from, n, out to, out start, out end))
                {
                    // No stored target (or it vanished): default to the next frame.
                    if (!NextFrame(from, out to, out start, out end))
                    {
                        recordStatus = "Add a later POV Switch frame to create a movement.";
                        return;
                    }
                    n.take.Clear();
                }
                string conflict;
                if (FindConflict(from, start, end, out conflict))
                {
                    recordStatus = conflict;
                    return;
                }
                n.endTime = end;
                n.recordEnabled = true;
                recordStatus = "";
            }
            else n.recordEnabled = false;
            CancelTake("Take cancelled.");
            n.Save(from);
        }

        private static void DrawMovement(Frame from)
        {
            if (movementDrawnFrame != from)
            {
                movementDrawnFrame = from;
                movementModeOpen = movementTargetOpen = false;
                if (recordingFrom == null) recordStatus = "";
            }
            GUILayout.Label("Automated Frame Movement");
            float start;
            if (!KeyOf(from, out start)) return;

            List<KeyValuePair<float, Frame>> later = new List<KeyValuePair<float, Frame>>();
            foreach (KeyValuePair<float, Frame> entry in from.parent.keyframes)
                if (entry.Key > start) later.Add(entry);
            if (later.Count == 0)
            {
                GUILayout.Label("Add a later POV Switch frame to create a movement.");
                return;
            }

            if (recordingFrom != null)
            {
                GUILayout.Label(pendingSamples.Count == 0 ? "Armed. Play from the first frame or earlier." : "Recording camera movement...");
                if (GUILayout.Button("Cancel take")) CancelTake("Take cancelled.");
                return;
            }

            Movement m = ReadMovement(from);
            int mode = m.recordEnabled ? 1 : 0;
            int newMode = Dropdown(new string[] { "Off", "Record Movement" }, mode,
                ref movementModeOpen, ref movementTargetScroll);
            if (newMode != mode)
            {
                SetMovementMode(from, newMode == 1);
                m = ReadMovement(from);
            }
            if (recordStatus.Length > 0) GUILayout.Label(recordStatus);
            if (!m.recordEnabled) return;

            Frame to; float s2, end;
            bool hasTarget = ResolveEnd(from, m, out to, out s2, out end);

            GUILayout.Label("Move until frame:");
            string[] labels = new string[later.Count];
            int selected = -1;
            for (int i = 0; i < later.Count; ++i)
            {
                labels[i] = FrameLabel(later[i].Value, later[i].Key);
                if (hasTarget && later[i].Value == to) selected = i;
            }
            Vector2 scroll = movementTargetScroll;
            int picked = Dropdown(labels, selected, ref movementTargetOpen, ref scroll);
            movementTargetScroll = scroll;
            if (picked != selected && picked >= 0)
            {
                string conflict;
                if (FindConflict(from, start, later[picked].Key, out conflict))
                    recordStatus = conflict;
                else
                {
                    Movement n = new Movement((string)from.value);
                    n.endTime = later[picked].Key;
                    n.take.Clear();
                    n.Save(from);
                    recordStatus = "Target changed. Record a new take.";
                    m = ReadMovement(from);
                    hasTarget = ResolveEnd(from, m, out to, out s2, out end);
                }
            }
            if (!hasTarget)
            {
                GUILayout.Label("The target frame no longer exists. Choose another.");
                return;
            }

            GUILayout.Label(FrameLabel(from, start) + "  ->  " + FrameLabel(to, end));
            GUILayout.Label("Pause at or before the first frame, arm, then play and steer the camera until the target frame.");
            if (GUILayout.Button(m.take.Count >= 2 ? "Arm replacement take" : "Arm recording"))
            {
                float now = TimelineCompatibility.GetPlaybackTime();
                if (timelinePlaying || now > start || !from.parent.enabled)
                    recordStatus = "Enable the track and pause at or before the first frame.";
                else
                {
                    recordingFrom = from;
                    recordingTo = to;
                    recordStart = start;
                    recordEnd = end;
                    lastRecordTime = now;
                    recordStatus = "";
                    playbackPose = null;
                }
            }
            if (m.take.Count >= 2) GUILayout.Label("Saved take: " + m.take.Count + " samples");
        }
    }
}
