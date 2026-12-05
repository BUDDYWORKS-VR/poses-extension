#if UNITY_EDITOR
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;
using System.Collections.Generic;
using System.Text.RegularExpressions;

// BUDDYWORKS Posebank Creator: merges pose clips into one 60 fps posebank.
// A loose pose clip contributes one pose. A clip that is itself a posebank
// (several distinct poses at different key times) is split into its poses;
// held poses are collapsed and a trailing loop pose is dropped. One key per
// union binding per pose, gaps default-filled, linear tangents, optional loop
// pose appended. Overwrites preserve GUID, wipe stale events, and stopTime is
// set to the last pose, like the built-in posebanks.

namespace BUDDYWORKS.PosesExtension
{
    public class AnimationMergerWindow : EditorWindow
    {
        private const string LoopTooltip =
            "If enabled, the first pose is appended again at the end of the merged clip, " +
            "so the posebank loops seamlessly back to its start.\n\n" +
            "Default: enabled.";

        private const float TargetFrameRate = 60f;
        private const float TimeEpsilon = 0.0001f;
        private const float ValueEpsilon = 0.0001f;

        // PE/Float syncs with 8 bits (steps of 1/127, so 128 distinct values in 0..1).
        // With more keyed poses than that, neighbouring poses are closer together than
        // one sync step and remote players cannot land on all of them.
        private const int MaxRemoteResolvablePoses = 128;

        // Root motion and IK goal curves of a humanoid clip. Unlike muscles, 0 is not a
        // neutral value for these (a zero quaternion is not even a valid rotation).
        private static readonly Regex MotionOrGoalBinding =
            new Regex(@"^(Root|LeftFoot|RightFoot|LeftHand|RightHand)[TQ]\.[xyzw]$");

        [SerializeField] private List<AnimationClip> clipsToMerge = new List<AnimationClip>();
        [SerializeField] private bool loopPosebank = true;

        private SerializedObject serializedObj;
        private SerializedProperty clipsProp;
        private SerializedProperty loopPosebankProp;
        private ReorderableList reorderableList;
        private Vector2 scrollPos;
        private GUIContent loopToggleContent;

        private readonly Dictionary<AnimationClip, (int dirtyCount, int poses)> poseCountCache =
            new Dictionary<AnimationClip, (int dirtyCount, int poses)>();

        [MenuItem("BUDDYWORKS/Poses Extension/Create Custom Posebank")]
        public static void ShowWindow()
        {
            var window = GetWindow<AnimationMergerWindow>("Posebank Creator");
            window.minSize = new Vector2(400, 300);
        }

        private void OnEnable()
        {
            serializedObj = new SerializedObject(this);
            clipsProp = serializedObj.FindProperty("clipsToMerge");
            loopPosebankProp = serializedObj.FindProperty("loopPosebank");
            loopToggleContent = new GUIContent("Loop Posebank", LoopTooltip);

            reorderableList = new ReorderableList(serializedObj,
                clipsProp,
                true, true, true, true);

            reorderableList.drawHeaderCallback = (Rect rect) => {
                EditorGUI.LabelField(rect, "Drag your pose clips or posebanks into this window.");
            };

            reorderableList.drawElementCallback = (Rect rect, int index, bool isActive, bool isFocused) => {
                var element = reorderableList.serializedProperty.GetArrayElementAtIndex(index);
                rect.y += 2;
                const float countWidth = 70f;
                float lineHeight = EditorGUIUtility.singleLineHeight;
                EditorGUI.PropertyField(
                    new Rect(rect.x, rect.y, rect.width - countWidth - 4f, lineHeight),
                    element, GUIContent.none);

                if (element.objectReferenceValue is AnimationClip clip)
                {
                    int poses = GetCachedPoseCount(clip);
                    EditorGUI.LabelField(
                        new Rect(rect.xMax - countWidth, rect.y, countWidth, lineHeight),
                        poses == 1 ? "1 pose" : $"{poses} poses",
                        EditorStyles.miniLabel);
                }
            };
        }

        private void OnGUI()
        {
            serializedObj.Update();
            HandleDragAndDrop();

            EditorGUILayout.HelpBox(
                "Merges pose clips into a single posebank animation, one pose per frame. " +
                "Clips that already contain several poses (posebanks) are split into their " +
                "individual poses.",
                MessageType.Info);

            EditorGUILayout.Space(8);

            scrollPos = EditorGUILayout.BeginScrollView(scrollPos);
            reorderableList.DoLayoutList();
            if (clipsToMerge.Count == 0)
            {
                EditorGUILayout.HelpBox(
                    "Drop AnimationClips here to get started.",
                    MessageType.None);
            }
            EditorGUILayout.EndScrollView();

            EditorGUILayout.Space(8);

            EditorGUILayout.PropertyField(loopPosebankProp, loopToggleContent);

            EditorGUILayout.Space(8);

            bool hasAnyClip = clipsToMerge.Exists(c => c != null);
            EditorGUI.BeginDisabledGroup(!hasAnyClip);
            if (GUILayout.Button("Merge Poses & Save as...", GUILayout.Height(30)))
            {
                MergeAndSave();
            }
            EditorGUI.EndDisabledGroup();

            serializedObj.ApplyModifiedProperties();
        }

        private void HandleDragAndDrop()
        {
            Event evt = Event.current;
            Rect dropArea = new Rect(0, 0, position.width, position.height);

            if ((evt.type == EventType.DragUpdated || evt.type == EventType.DragPerform)
                && dropArea.Contains(evt.mousePosition))
            {
                bool hasClips = System.Array.Exists(
                    DragAndDrop.objectReferences, o => o is AnimationClip);
                if (!hasClips) return;

                DragAndDrop.visualMode = DragAndDropVisualMode.Copy;
                if (evt.type == EventType.DragPerform)
                {
                    DragAndDrop.AcceptDrag();

                    int added = 0;
                    var batchSeen = new HashSet<AnimationClip>();
                    foreach (Object draggedObject in DragAndDrop.objectReferences)
                    {
                        if (draggedObject is AnimationClip clip
                            && !clipsToMerge.Contains(clip)
                            && batchSeen.Add(clip))
                        {
                            int idx = clipsProp.arraySize;
                            clipsProp.InsertArrayElementAtIndex(idx);
                            clipsProp.GetArrayElementAtIndex(idx).objectReferenceValue = clip;
                            added++;
                        }
                    }

                    if (added < DragAndDrop.objectReferences.Length)
                    {
                        Debug.LogWarning(
                            "Some dragged items were skipped: they were either not " +
                            "AnimationClips or already in the list.");
                    }

                    evt.Use();
                }
            }
        }

        private int GetCachedPoseCount(AnimationClip clip)
        {
            int dirtyCount = EditorUtility.GetDirtyCount(clip);
            if (poseCountCache.TryGetValue(clip, out var cached) && cached.dirtyCount == dirtyCount)
            {
                return cached.poses;
            }

            int poses = ClipPoses.Analyze(clip).PoseTimes.Count;
            poseCountCache[clip] = (dirtyCount, poses);
            return poses;
        }

        private void MergeAndSave()
        {
            var analyzed = new List<ClipPoses>();
            var seen = new HashSet<AnimationClip>();
            foreach (AnimationClip clip in clipsToMerge)
            {
                if (clip == null || !seen.Add(clip)) continue;
                analyzed.Add(ClipPoses.Analyze(clip));
            }

            if (analyzed.Count == 0) return;

            int skipped = clipsToMerge.Count - analyzed.Count;
            if (skipped > 0)
            {
                Debug.Log($"Merge skipped {skipped} null or duplicate list entr"
                    + $"{(skipped == 1 ? "y" : "ies")}; remaining poses are packed "
                    + "one frame apart.");
            }

            var poses = new List<(ClipPoses source, float time)>();
            foreach (ClipPoses clipPoses in analyzed)
            {
                foreach (float time in clipPoses.PoseTimes)
                {
                    poses.Add((clipPoses, time));
                }
            }

            int poseCount = poses.Count;
            bool loop = loopPosebankProp.boolValue;
            if (loop) poses.Add(poses[0]);

            if (poses.Count > MaxRemoteResolvablePoses
                && !EditorUtility.DisplayDialog(
                    "Large Posebank",
                    $"The merged posebank would have {poses.Count} keyed poses. PE/Float is " +
                    $"synced in steps of 1/127, so with more than {MaxRemoteResolvablePoses} " +
                    "poses other players cannot see every pose exactly.\n\n" +
                    "If one of the clips is a regular animation rather than a posebank, " +
                    "remove it and merge again.",
                    "Merge Anyway", "Cancel"))
            {
                return;
            }

            string path = EditorUtility.SaveFilePanelInProject(
                "Save Merged Animation", "MergedPoses", "anim", "Select save location");

            if (string.IsNullOrEmpty(path)) return;

            AnimationClip existingClip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
            Object existingAsset = AssetDatabase.LoadMainAssetAtPath(path);
            if (existingClip == null && existingAsset != null)
            {
                EditorUtility.DisplayDialog(
                    "Cannot Save",
                    "The selected path already contains a non-AnimationClip asset. " +
                    "Choose a different name or location.",
                    "OK");
                return;
            }

            if (existingClip != null && analyzed.Exists(c => c.Clip == existingClip))
            {
                EditorUtility.DisplayDialog(
                    "Cannot Save",
                    "The selected file is one of the clips being merged. Choose a " +
                    "different name or location.",
                    "OK");
                return;
            }

            foreach (ClipPoses clipPoses in analyzed)
            {
                if (clipPoses.PoseTimes.Count > 1 || clipPoses.CollapsedHolds > 0
                    || clipPoses.DroppedLoopPose)
                {
                    Debug.Log(
                        $"Clip '{clipPoses.Clip.name}' looks like a posebank: split into "
                        + $"{clipPoses.PoseTimes.Count} poses"
                        + (clipPoses.CollapsedHolds > 0
                            ? $", {clipPoses.CollapsedHolds} held key(s) collapsed" : "")
                        + (clipPoses.DroppedLoopPose ? ", trailing loop pose dropped" : "")
                        + ".");
                }
            }

            AnimationClip newClip = existingClip != null ? existingClip : new AnimationClip();

            if (existingClip != null)
            {
                Undo.RegisterCompleteObjectUndo(newClip, "Merge Poses");
                newClip.ClearCurves();
            }

            newClip.frameRate = TargetFrameRate;

            // Union of all bindings. The reference value of a binding is its value in
            // the first pose that animates it; it fills poses whose clip lacks it.
            var floatBindings = new List<EditorCurveBinding>();
            var floatReference = new Dictionary<EditorCurveBinding, float>();
            var objectBindings = new List<EditorCurveBinding>();
            var objectReference = new Dictionary<EditorCurveBinding, Object>();

            foreach (ClipPoses clipPoses in analyzed)
            {
                float firstPose = clipPoses.PoseTimes[0];
                foreach (var kvp in clipPoses.FloatCurves)
                {
                    if (floatReference.ContainsKey(kvp.Key)) continue;
                    floatBindings.Add(kvp.Key);
                    floatReference[kvp.Key] = kvp.Value.Evaluate(firstPose);
                }
                foreach (var kvp in clipPoses.ObjectCurves)
                {
                    if (objectReference.ContainsKey(kvp.Key)) continue;
                    objectBindings.Add(kvp.Key);
                    objectReference[kvp.Key] = SampleObjectCurve(kvp.Value, firstPose);
                }
            }

            var floatCurves = new Dictionary<EditorCurveBinding, AnimationCurve>();
            foreach (var binding in floatBindings) floatCurves[binding] = new AnimationCurve();

            var objectCurves = new Dictionary<EditorCurveBinding, List<ObjectReferenceKeyframe>>();
            foreach (var binding in objectBindings)
            {
                objectCurves[binding] = new List<ObjectReferenceKeyframe>();
            }

            for (int i = 0; i < poses.Count; i++)
            {
                ClipPoses source = poses[i].source;
                float sourceTime = poses[i].time;
                float targetTime = i / TargetFrameRate;

                foreach (var binding in floatBindings)
                {
                    float value = source.FloatCurves.TryGetValue(binding, out AnimationCurve curve)
                        ? curve.Evaluate(sourceTime)
                        : GetDefaultFloatValue(binding, floatReference);
                    floatCurves[binding].AddKey(new Keyframe(targetTime, value));
                }

                foreach (var binding in objectBindings)
                {
                    Object value = source.ObjectCurves.TryGetValue(binding,
                            out ObjectReferenceKeyframe[] keys)
                        ? SampleObjectCurve(keys, sourceTime)
                        : objectReference[binding];
                    objectCurves[binding].Add(
                        new ObjectReferenceKeyframe { time = targetTime, value = value });
                }
            }

            foreach (var kvp in floatCurves)
            {
                ApplyLinearTangents(kvp.Value);
                AnimationUtility.SetEditorCurve(newClip, kvp.Key, kvp.Value);
            }

            foreach (var kvp in objectCurves)
            {
                AnimationUtility.SetObjectReferenceCurve(newClip, kvp.Key, kvp.Value.ToArray());
            }

            // Settings go on after the curves so writing curves cannot change them.
            // Like the built-in posebanks, the clip ends on its last pose: pose i sits at
            // normalized time i / (poses - 1), which is what PE/Float drives.
            AnimationClipSettings settings = AnimationUtility.GetAnimationClipSettings(newClip);
            settings.loopTime = false;
            settings.mirror = false;
            settings.startTime = 0f;
            settings.stopTime = Mathf.Max(poses.Count - 1, 1) / TargetFrameRate;

            settings.loopBlendOrientation = true;
            settings.keepOriginalOrientation = true;
            settings.orientationOffsetY = 0f;

            settings.loopBlendPositionY = true;
            settings.keepOriginalPositionY = true;
            settings.level = 0f;

            settings.loopBlendPositionXZ = true;
            settings.keepOriginalPositionXZ = true;

            AnimationUtility.SetAnimationClipSettings(newClip, settings);
            AnimationUtility.SetAnimationEvents(newClip, new AnimationEvent[0]);

            if (existingClip == null)
            {
                AssetDatabase.CreateAsset(newClip, path);
            }
            else
            {
                EditorUtility.SetDirty(newClip);
            }

            AssetDatabase.SaveAssets();
            poseCountCache.Clear();

            Debug.Log(
                $"Merged {poseCount} poses from {analyzed.Count} clip"
                + $"{(analyzed.Count == 1 ? "" : "s")} into {path}. "
                + "GUID was preserved if the file existed.");
        }

        private static void ApplyLinearTangents(AnimationCurve curve)
        {
            // Set the modes on the curve itself: AnimationUtility recomputes the linear
            // slopes and stores the Linear mode, so the keys match the built-in banks.
            for (int i = 0; i < curve.length; i++)
            {
                AnimationUtility.SetKeyLeftTangentMode(curve, i, AnimationUtility.TangentMode.Linear);
                AnimationUtility.SetKeyRightTangentMode(curve, i, AnimationUtility.TangentMode.Linear);
            }
        }

        private static float GetDefaultFloatValue(
            EditorCurveBinding binding, Dictionary<EditorCurveBinding, float> references)
        {
            if (binding.type == typeof(Animator) && string.IsNullOrEmpty(binding.path)
                && !MotionOrGoalBinding.IsMatch(binding.propertyName))
            {
                return 0f; // Humanoid muscle: 0 is the neutral muscle value.
            }

            if (references.TryGetValue(binding, out float value)) return value;
            return binding.propertyName.EndsWith("Q.w") ? 1f : 0f;
        }

        private static Object SampleObjectCurve(ObjectReferenceKeyframe[] keys, float time)
        {
            Object value = keys[0].value;
            foreach (ObjectReferenceKeyframe key in keys)
            {
                if (key.time > time + TimeEpsilon) break;
                value = key.value;
            }
            return value;
        }

        // The poses one source clip contributes: every distinct key time inside the
        // clip's range, with held poses (same pose keyed twice) collapsed and a
        // trailing copy of the first pose (a loop pose) dropped.
        private sealed class ClipPoses
        {
            public AnimationClip Clip;
            public readonly Dictionary<EditorCurveBinding, AnimationCurve> FloatCurves =
                new Dictionary<EditorCurveBinding, AnimationCurve>();
            public readonly Dictionary<EditorCurveBinding, ObjectReferenceKeyframe[]> ObjectCurves =
                new Dictionary<EditorCurveBinding, ObjectReferenceKeyframe[]>();
            public readonly List<float> PoseTimes = new List<float>();
            public int CollapsedHolds;
            public bool DroppedLoopPose;

            public static ClipPoses Analyze(AnimationClip clip)
            {
                var result = new ClipPoses { Clip = clip };
                var keyTimes = new List<float>();

                foreach (var binding in AnimationUtility.GetCurveBindings(clip))
                {
                    AnimationCurve curve = AnimationUtility.GetEditorCurve(clip, binding);
                    if (curve == null || curve.length == 0) continue;
                    result.FloatCurves[binding] = curve;
                    foreach (Keyframe key in curve.keys) keyTimes.Add(key.time);
                }

                foreach (var binding in AnimationUtility.GetObjectReferenceCurveBindings(clip))
                {
                    ObjectReferenceKeyframe[] keys =
                        AnimationUtility.GetObjectReferenceCurve(clip, binding);
                    if (keys == null || keys.Length == 0) continue;
                    result.ObjectCurves[binding] = keys;
                    foreach (ObjectReferenceKeyframe key in keys) keyTimes.Add(key.time);
                }

                AnimationClipSettings settings = AnimationUtility.GetAnimationClipSettings(clip);
                float start = settings.startTime;
                float stop = settings.stopTime;
                bool hasRange = stop > start;

                keyTimes.Sort();
                var candidates = new List<float>();
                foreach (float time in keyTimes)
                {
                    if (hasRange && (time < start - TimeEpsilon || time > stop + TimeEpsilon))
                    {
                        continue;
                    }
                    if (candidates.Count == 0
                        || time - candidates[candidates.Count - 1] > TimeEpsilon)
                    {
                        candidates.Add(time);
                    }
                }
                if (candidates.Count == 0) candidates.Add(hasRange ? start : 0f);

                foreach (float time in candidates)
                {
                    if (result.PoseTimes.Count > 0
                        && result.SamePose(result.PoseTimes[result.PoseTimes.Count - 1], time))
                    {
                        result.CollapsedHolds++;
                        continue;
                    }
                    result.PoseTimes.Add(time);
                }

                int count = result.PoseTimes.Count;
                if (count > 2 && result.SamePose(result.PoseTimes[0], result.PoseTimes[count - 1]))
                {
                    result.PoseTimes.RemoveAt(count - 1);
                    result.DroppedLoopPose = true;
                }

                return result;
            }

            private bool SamePose(float a, float b)
            {
                foreach (AnimationCurve curve in FloatCurves.Values)
                {
                    if (Mathf.Abs(curve.Evaluate(a) - curve.Evaluate(b)) > ValueEpsilon) return false;
                }
                foreach (ObjectReferenceKeyframe[] keys in ObjectCurves.Values)
                {
                    if (SampleObjectCurve(keys, a) != SampleObjectCurve(keys, b)) return false;
                }
                return true;
            }
        }
    }
}
#endif
