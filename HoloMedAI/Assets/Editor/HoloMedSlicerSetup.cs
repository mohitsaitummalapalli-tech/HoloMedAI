using System;
using System.Collections.Generic;
using HoloMedAI.Anatomy;
using HoloMedAI.Gestures;
using UnityEditor;
using UnityEditor.Events;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace HoloMedAI.EditorTools
{
    /// <summary>
    /// HoloMed AI - True 3D Finger-as-Knife Slicer Stage & Material Setup Utility
    /// File: Assets/Editor/HoloMedSlicerSetup.cs
    ///
    /// Menu Items:
    /// - HoloMed/Organ Slicer/Setup Knife Slicer (Clean Stage) (Edit Mode)
    /// - HoloMed/Organ Slicer/Reset Heart (Play Mode)
    /// </summary>
    public static class HoloMedSlicerSetup
    {
        private const string UrpLitShaderName = "Universal Render Pipeline/Lit";
        private const string HeartModelPath = "Assets/Models/Human Heart.obj";
        private const string HeartMaterialPath = "Assets/Models/HeartMaterial.mat";
        private const string HeartDiffusePath = "Assets/Models/Heart_Diffuse.png";
        private const string InteriorMaterialPath = "Assets/Models/HeartCutInteriorMaterial.mat";

        [MenuItem("HoloMed/Organ Slicer/Setup Knife Slicer (Clean Stage)", false, 20)]
        public static void SetupKnifeSlicer()
        {
            if (Application.isPlaying)
            {
                Debug.LogWarning("[HoloMedSlicerSetup] Exit Play Mode before running Setup Knife Slicer (Clean Stage).");
                return;
            }

            // 1. Ensure Human Heart.obj has Read/Write Enabled so MeshKnifeSlicer can split triangles at runtime
            ModelImporter modelImporter = AssetImporter.GetAtPath(HeartModelPath) as ModelImporter;
            if (modelImporter != null && !modelImporter.isReadable)
            {
                modelImporter.isReadable = true;
                modelImporter.SaveAndReimport();
                Debug.Log($"[HoloMedSlicerSetup] Enabled Read/Write on {HeartModelPath}.");
            }

            // 2. Clean all leftover SlicePlane, SliceHandle, and stale SlicedPiecesRoot objects from scene
            var activeScene = EditorSceneManager.GetActiveScene();
            GameObject[] roots = activeScene.GetRootGameObjects();
            List<GameObject> toDestroy = new List<GameObject>();

            foreach (GameObject root in roots)
            {
                if (root == null) continue;
                foreach (Transform t in root.GetComponentsInChildren<Transform>(true))
                {
                    if (t == null) continue;
                    if (t.name.StartsWith("SlicePlane", StringComparison.OrdinalIgnoreCase) ||
                        t.name.StartsWith("SliceHandle", StringComparison.OrdinalIgnoreCase) ||
                        t.name.StartsWith("SlicedPiecesRoot", StringComparison.OrdinalIgnoreCase) ||
                        t.name.StartsWith("MeshKnifeCutTrail", StringComparison.OrdinalIgnoreCase))
                    {
                        toDestroy.Add(t.gameObject);
                    }
                }
            }

            int removedCount = 0;
            for (int i = toDestroy.Count - 1; i >= 0; i--)
            {
                if (toDestroy[i] != null)
                {
                    Undo.DestroyObjectImmediate(toDestroy[i]);
                    removedCount++;
                }
            }

            // 3. Restore URP/Lit HeartMaterial + Heart_Diffuse.png and create solid myocardial interior cap material
            Shader urpLit = Shader.Find(UrpLitShaderName) ?? Shader.Find("Standard");
            Material heartMat = AssetDatabase.LoadAssetAtPath<Material>(HeartMaterialPath);
            Texture2D diffuseTex = AssetDatabase.LoadAssetAtPath<Texture2D>(HeartDiffusePath);

            if (urpLit != null)
            {
                if (heartMat == null)
                {
                    heartMat = new Material(urpLit);
                    AssetDatabase.CreateAsset(heartMat, HeartMaterialPath);
                }
                else if (heartMat.shader != urpLit)
                {
                    heartMat.shader = urpLit;
                }

                if (diffuseTex != null && heartMat.HasProperty("_BaseMap"))
                {
                    heartMat.SetTexture("_BaseMap", diffuseTex);
                }
                if (heartMat.HasProperty("_BaseColor"))
                {
                    heartMat.SetColor("_BaseColor", new Color(0.95f, 0.42f, 0.48f, 1.0f));
                }
                if (heartMat.HasProperty("_Smoothness")) heartMat.SetFloat("_Smoothness", 0.25f);
                if (heartMat.HasProperty("_Metallic")) heartMat.SetFloat("_Metallic", 0.0f);
                EditorUtility.SetDirty(heartMat);
            }

            Material interiorMat = AssetDatabase.LoadAssetAtPath<Material>(InteriorMaterialPath);
            if (urpLit != null)
            {
                if (interiorMat == null)
                {
                    interiorMat = new Material(urpLit);
                    AssetDatabase.CreateAsset(interiorMat, InteriorMaterialPath);
                }
                else if (interiorMat.shader != urpLit)
                {
                    interiorMat.shader = urpLit;
                }

                if (interiorMat.HasProperty("_BaseColor"))
                {
                    interiorMat.SetColor("_BaseColor", new Color(0.56f, 0.08f, 0.10f, 1.0f));
                }
                if (interiorMat.HasProperty("_Color"))
                {
                    interiorMat.SetColor("_Color", new Color(0.56f, 0.08f, 0.10f, 1.0f));
                }
                if (interiorMat.HasProperty("_Smoothness")) interiorMat.SetFloat("_Smoothness", 0.35f);
                if (interiorMat.HasProperty("_Metallic")) interiorMat.SetFloat("_Metallic", 0.0f);
                if (interiorMat.HasProperty("_Cull")) interiorMat.SetFloat("_Cull", 0.0f);
                if (interiorMat.HasProperty("_EmissionColor"))
                {
                    interiorMat.EnableKeyword("_EMISSION");
                    interiorMat.SetColor("_EmissionColor", new Color(0.18f, 0.025f, 0.032f, 1.0f));
                }
                EditorUtility.SetDirty(interiorMat);
            }

            // 4. Configure Heart renderers, attach MeshKnifeSlicer & SlicedPieceController, and disable legacy shader slicers
            GameObject heartObj = GameObject.Find("Heart");
            MeshKnifeSlicer knifeSlicer = null;
            SlicedPieceController pieceController = null;

            if (heartObj != null)
            {
                foreach (MeshRenderer mr in heartObj.GetComponentsInChildren<MeshRenderer>(true))
                {
                    if (mr == null) continue;
                    mr.enabled = true;
                    if (heartMat != null)
                    {
                        Material[] mats = new Material[Mathf.Max(1, mr.sharedMaterials.Length)];
                        for (int i = 0; i < mats.Length; i++) mats[i] = heartMat;
                        mr.sharedMaterials = mats;
                    }
                    EditorUtility.SetDirty(mr);
                }

                if (!heartObj.TryGetComponent<MeshKnifeSlicer>(out knifeSlicer) || knifeSlicer == null)
                {
                    knifeSlicer = Undo.AddComponent<MeshKnifeSlicer>(heartObj);
                }

                knifeSlicer.enabled = true;
                knifeSlicer.TargetModel = heartObj.transform;
                knifeSlicer.CutInteriorMaterial = interiorMat;
                EditorUtility.SetDirty(knifeSlicer);

                if (!heartObj.TryGetComponent<SlicedPieceController>(out pieceController) || pieceController == null)
                {
                    pieceController = Undo.AddComponent<SlicedPieceController>(heartObj);
                }

                pieceController.enabled = true;
                pieceController.KnifeSlicer = knifeSlicer;
                EditorUtility.SetDirty(pieceController);
            }
            else
            {
                Debug.LogWarning("[HoloMedSlicerSetup] Could not find root GameObject named 'Heart' in active scene.");
            }

            foreach (OrganSlicer oldSlicer in UnityEngine.Object.FindObjectsByType<OrganSlicer>(FindObjectsInactive.Include))
            {
                if (oldSlicer == null) continue;
                oldSlicer.isSliced = false;
                oldSlicer.slicePlaneTransform = null;
                oldSlicer.enabled = false;
                EditorUtility.SetDirty(oldSlicer);
            }

            foreach (VirtualSlicingController oldVsc in UnityEngine.Object.FindObjectsByType<VirtualSlicingController>(FindObjectsInactive.Include))
            {
                if (oldVsc == null) continue;
                oldVsc.enabled = false;
                EditorUtility.SetDirty(oldVsc);
            }

            foreach (GestureReceiver gr in UnityEngine.Object.FindObjectsByType<GestureReceiver>(FindObjectsInactive.Include))
            {
                if (gr == null) continue;
                while (gr.OnSliceEvent.GetPersistentEventCount() > 0)
                {
                    UnityEventTools.RemovePersistentListener(gr.OnSliceEvent, 0);
                }
                while (gr.OnPinchEvent.GetPersistentEventCount() > 0)
                {
                    UnityEventTools.RemovePersistentListener(gr.OnPinchEvent, 0);
                }
                if (knifeSlicer != null)
                {
                    gr.KnifeSlicer = knifeSlicer;
                }
                if (pieceController != null)
                {
                    gr.PieceController = pieceController;
                }
                EditorUtility.SetDirty(gr);
            }

            AssetDatabase.SaveAssets();
            EditorSceneManager.MarkSceneDirty(activeScene);
            Debug.Log($"<color=#22D3EE>[HoloMedSlicerSetup]</color> Clean Knife Slicer stage ready (removed {removedCount} leftover slice object(s), restored URP Lit HeartMaterial, created HeartCutInteriorMaterial, wired MeshKnifeSlicer).");
        }

        [MenuItem("HoloMed/Organ Slicer/Reset Heart (Play Mode)", false, 22)]
        public static void ResetHeartMenu()
        {
            if (!Application.isPlaying)
            {
                Debug.LogWarning("[HoloMedSlicerSetup] Reset Heart runs in Play Mode (or press 'R' while playing).");
                return;
            }

            MeshKnifeSlicer knifeSlicer = UnityEngine.Object.FindAnyObjectByType<MeshKnifeSlicer>();
            if (knifeSlicer != null)
            {
                knifeSlicer.ResetHeart();
            }
            else
            {
                Debug.LogWarning("[HoloMedSlicerSetup] No MeshKnifeSlicer found in active scene.");
            }

            OrganSlicer slicer = UnityEngine.Object.FindAnyObjectByType<OrganSlicer>();
            if (slicer != null && slicer.enabled)
            {
                slicer.ResetSlice();
            }

            VirtualSlicingController vsc = UnityEngine.Object.FindAnyObjectByType<VirtualSlicingController>();
            if (vsc != null && vsc.enabled)
            {
                vsc.ResetSlicing();
            }
        }
    }
}
