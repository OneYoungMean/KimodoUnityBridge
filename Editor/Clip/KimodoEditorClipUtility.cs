using System;
using UnityEditor;
using UnityEngine;

namespace KimodoBridge.Editor
{
    internal static class KimodoEditorClipUtility
    {
        internal static void ApplyMuscleClipSettings(AnimationClip clip)
        {
            if (clip == null)
            {
                return;
            }

            AnimationClipSettings settings = AnimationUtility.GetAnimationClipSettings(clip);
            settings.loopTime = false;
            // AnimationClipInspector binds the Rotation "Bake Into Pose"
            // checkbox to loopBlendOrientation (m_LoopBlendOrientation).
            settings.loopBlendOrientation = true;
            // This is the separate "Based Upon" dropdown; preserve Original.
            settings.keepOriginalOrientation = true;
            settings.keepOriginalPositionY = true;
            settings.loopBlendPositionXZ = true;
            // Planar root translation remains extracted independently.
            settings.keepOriginalPositionXZ = false;
            settings.heightFromFeet = true;
            //settings.loopBlendPositionY = true;
            AnimationUtility.SetAnimationClipSettings(clip, settings);
        }

        internal static void ApplyRootOrientationBakeSetting(AnimationClip clip)
        {
            // Generated clips can still report humanMotion == false while they
            // are being authored (the Humanoid flag is inferred after curves
            // are written/imported).  The setting itself is valid on the
            // AnimationClip and must be written independently of that flag.
            if (clip == null)
            {
                return;
            }

            AnimationClipSettings settings = AnimationUtility.GetAnimationClipSettings(clip);
            // AnimationClipInspector draws Bake Into Pose from
            // AnimationClipSettings.loopBlendOrientation.  The similarly
            // named keepOriginalOrientation field controls "Based Upon".
            settings.loopBlendOrientation = true;
            AnimationUtility.SetAnimationClipSettings(clip, settings);
            EditorUtility.SetDirty(clip);
            if (!string.IsNullOrWhiteSpace(AssetDatabase.GetAssetPath(clip)))
            {
                AssetDatabase.SaveAssetIfDirty(clip);
            }
        }

        internal static void ApplyLoopTime(AnimationClip clip, bool enabled)
        {
            if (clip == null) return;
            AnimationClipSettings settings = AnimationUtility.GetAnimationClipSettings(clip);
            settings.loopTime = enabled;
            AnimationUtility.SetAnimationClipSettings(clip, settings);
            EditorUtility.SetDirty(clip);
        }

        internal static void ApplyLocomotionPlaybackSettings(AnimationClip clip, bool extractPlanarRootMotion)
        {
            if (clip == null) return;
            AnimationClipSettings settings = AnimationUtility.GetAnimationClipSettings(clip);
            // Keep the authored root curves intact. This only controls whether
            // Unity extracts XZ displacement from the clip during playback.
            settings.keepOriginalPositionXZ = !extractPlanarRootMotion;
            AnimationUtility.SetAnimationClipSettings(clip, settings);
            EditorUtility.SetDirty(clip);
        }

        public static bool CanApplyClipDirectlyToProfileSkeleton(
            AnimationClip clip,
            GameObject bindingObject,
            string modelName,
            out string error)
        {
            error = string.Empty;
            if (clip == null)
            {
                error = "Clip is null.";
                return false;
            }

            if (bindingObject == null)
            {
                error = "Binding object is null.";
                return false;
            }

            Transform root = bindingObject.transform;
            if (root == null)
            {
                error = "Binding root is null.";
                return false;
            }

            if (!KimodoProfileSkeletonUtility.TryResolveProfileSkeleton(modelName, root, out _, out _, out _, out error))
            {
                return false;
            }

            var animator = bindingObject.GetComponent<Animator>();
            var avatar = animator == null ? null : animator.avatar;
            if (avatar != null && avatar.isHuman)
            {
                return false;
            }

            EditorCurveBinding[] bindings = AnimationUtility.GetCurveBindings(clip);
            for (int i = 0; i < bindings.Length; i++)
            {
                if (!CanResolveBindingOnHierarchy(root, bindings[i].path, bindings[i].type, out error))
                {
                    return false;
                }
            }

            EditorCurveBinding[] objectBindings = AnimationUtility.GetObjectReferenceCurveBindings(clip);
            for (int i = 0; i < objectBindings.Length; i++)
            {
                if (!CanResolveBindingOnHierarchy(root, objectBindings[i].path, objectBindings[i].type, out error))
                {
                    return false;
                }
            }

            return true;
        }

        public static void CopyClipData(AnimationClip sourceClip, AnimationClip targetClip, bool forceNoLoopKeepY = false)
        {
            if (sourceClip == null || targetClip == null)
            {
                return;
            }

            if (ReferenceEquals(sourceClip, targetClip))
            {
                return;
            }

            targetClip.ClearCurves();
            targetClip.frameRate = sourceClip.frameRate > 0f ? sourceClip.frameRate : targetClip.frameRate;
            if (forceNoLoopKeepY)
            {
                AnimationUtility.SetAnimationClipSettings(
                    targetClip,
                    new AnimationClipSettings
                    {
                        loopTime = false,
                        keepOriginalPositionY = true
                    });
            }
            else
            {
                AnimationUtility.SetAnimationClipSettings(targetClip, AnimationUtility.GetAnimationClipSettings(sourceClip));
            }

            EditorCurveBinding[] bindings = AnimationUtility.GetCurveBindings(sourceClip);
            for (int i = 0; i < bindings.Length; i++)
            {
                EditorCurveBinding binding = bindings[i];
                AnimationCurve curve = AnimationUtility.GetEditorCurve(sourceClip, binding);
                if (curve != null)
                {
                    targetClip.SetCurve(binding.path, binding.type, binding.propertyName, curve);
                }
            }

            EditorCurveBinding[] objectBindings = AnimationUtility.GetObjectReferenceCurveBindings(sourceClip);
            for (int i = 0; i < objectBindings.Length; i++)
            {
                EditorCurveBinding binding = objectBindings[i];
                ObjectReferenceKeyframe[] curve = AnimationUtility.GetObjectReferenceCurve(sourceClip, binding);
                if (curve != null)
                {
                    AnimationUtility.SetObjectReferenceCurve(targetClip, binding, curve);
                }
            }

            AnimationEvent[] events = AnimationUtility.GetAnimationEvents(sourceClip);
            if (events != null)
            {
                AnimationUtility.SetAnimationEvents(targetClip, events);
            }
        }

        private static bool CanResolveBindingOnHierarchy(
            Transform bindingRoot,
            string bindingPath,
            Type bindingType,
            out string error)
        {
            error = string.Empty;

            if (bindingType == typeof(Animator))
            {
                error = $"Binding '{bindingPath}' targets Animator and still requires avatar support.";
                return false;
            }

            if (!TryResolveBindingTransform(bindingRoot, bindingPath, out Transform targetTransform, out bool ambiguous))
            {
                error = ambiguous
                    ? $"Binding path '{bindingPath}' matches multiple transforms under '{bindingRoot.name}'."
                    : $"Binding path '{bindingPath}' was not found under '{bindingRoot.name}'.";
                return false;
            }

            if (bindingType == null || bindingType == typeof(Transform) || bindingType == typeof(GameObject))
            {
                return true;
            }

            if (targetTransform.GetComponent(bindingType) != null)
            {
                return true;
            }

            error = $"Binding '{bindingPath}' requires component '{bindingType.Name}' which is missing on '{targetTransform.name}'.";
            return false;
        }

        private static bool TryResolveBindingTransform(
            Transform bindingRoot,
            string bindingPath,
            out Transform targetTransform,
            out bool ambiguous)
        {
            targetTransform = null;
            ambiguous = false;

            if (bindingRoot == null)
            {
                return false;
            }

            string normalizedPath = NormalizeBindingPath(bindingPath);
            if (string.IsNullOrEmpty(normalizedPath))
            {
                targetTransform = bindingRoot;
                return true;
            }

            if (string.Equals(bindingRoot.name, normalizedPath, StringComparison.Ordinal))
            {
                targetTransform = bindingRoot;
                return true;
            }

            Transform direct = bindingRoot.Find(normalizedPath);
            if (direct != null)
            {
                targetTransform = direct;
                return true;
            }

            Transform[] allTransforms = bindingRoot.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < allTransforms.Length; i++)
            {
                Transform candidate = allTransforms[i];
                string relativePath = NormalizeBindingPath(AnimationUtility.CalculateTransformPath(candidate, bindingRoot));
                if (!IsCompatibleBindingPath(relativePath, normalizedPath))
                {
                    continue;
                }

                if (targetTransform != null && targetTransform != candidate)
                {
                    targetTransform = null;
                    ambiguous = true;
                    return false;
                }

                targetTransform = candidate;
            }

            return targetTransform != null;
        }

        private static bool IsCompatibleBindingPath(string hierarchyPath, string bindingPath)
        {
            if (string.Equals(hierarchyPath, bindingPath, StringComparison.Ordinal))
            {
                return true;
            }

            if (!string.IsNullOrEmpty(hierarchyPath) &&
                hierarchyPath.EndsWith("/" + bindingPath, StringComparison.Ordinal))
            {
                return true;
            }

            if (!string.IsNullOrEmpty(bindingPath) &&
                bindingPath.EndsWith("/" + hierarchyPath, StringComparison.Ordinal))
            {
                return true;
            }

            return false;
        }

        private static string NormalizeBindingPath(string path)
        {
            return (path ?? string.Empty).Replace('\\', '/').Trim('/');
        }
    }

    internal static class KimodoEditorObjectIdUtility
    {
        internal static UnityEngine.Object ObjectFromId(int objectId)
        {
            if (objectId == 0)
            {
                return null;
            }

#if UNITY_6000_0_OR_NEWER
            return EditorUtility.EntityIdToObject(objectId);
#else
            return EditorUtility.InstanceIDToObject(objectId);
#endif
        }
    }
}
