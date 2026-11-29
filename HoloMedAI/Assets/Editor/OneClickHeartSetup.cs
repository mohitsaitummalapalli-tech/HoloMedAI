using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.Events;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.UI;
using HoloMedAI.Gestures;
using HoloMedAI.Anatomy;
using HoloMedAI.Core;

/// <summary>
/// HoloMed AI - 1-Click Master Setup Utility
/// Provides a single consolidated menu item [HoloMed/1-Click Master Setup]
/// that executes the entire end-to-end setup and wiring pipeline:
/// 1. Destroys any existing Heart, Light, or UI objects from previous runs.
/// 2. Spawns the Heart root and Human Heart child.
/// 3. Loads HeartMaterial.mat, ensures shader is Universal Render Pipeline/Lit, assigns Heart_Diffuse.png to Base Map, and applies to Heart MeshRenderer.
/// 4. Calculates bounds and fixes the pivot point to the bottom base.
/// 5. Positions the Heart root at (0, -0.5f, 0).
/// 6. Attaches GestureReceiver, ModelManipulator, OrganSlicer, and VoiceCommandReceiver.
/// 7. Destroys MouseRotator completely.
/// 8. Enables GestureReceiver, ModelManipulator, and OrganSlicer.
/// 9. Disables VoiceCommandReceiver.
/// 10. Wires GestureReceiver UnityEvents directly to ModelManipulator and OrganSlicer.
/// 11. Configures the Main Camera with a dark void background (CameraClearFlags.SolidColor).
/// 12. Adjusts Directional Light and creates HoloProjectorLight for bottom-up holographic glow.
/// 13. Generates base UI Canvas (HoloMed_UI) with futuristic header text.
/// </summary>
[InitializeOnLoad]
public static class OneClickHeartSetup
{
    private const string RefreshSessionKey = "HoloMed_ClearedObsoleteMenus_Done";

    static OneClickHeartSetup()
    {
        EditorApplication.delayCall += () =>
        {
            if (!SessionState.GetBool(RefreshSessionKey, false))
            {
                SessionState.SetBool(RefreshSessionKey, true);
                AssetDatabase.Refresh();
            }
        };
    }

    private const string ModelPath = "Assets/Models/Human Heart.obj";
    private const string TexturePath = "Assets/Models/Heart_Diffuse.png";
    private const string MaterialPath = "Assets/Models/HeartMaterial.mat";
    private const string CrossSectionShaderName = "Custom/CrossSectionHeart";
    private const string UrpShaderName = "Universal Render Pipeline/Lit";

    [MenuItem("HoloMed/Wipe All Scene UI & Ring")]
    public static void WipeAllSceneUIAndRing()
    {
        if (Application.isPlaying)
        {
            Debug.LogWarning("[OneClickHeartSetup] Cannot wipe scene UI and ring during Play Mode. Exit Play Mode first.");
            return;
        }

        var activeScene = EditorSceneManager.GetActiveScene();
        GameObject[] roots = activeScene.GetRootGameObjects();
        List<GameObject> toDestroy = new List<GameObject>();

        foreach (GameObject root in roots)
        {
            if (root == null) continue;
            foreach (Transform t in root.GetComponentsInChildren<Transform>(true))
            {
                if (t == null) continue;
                string name = t.name;
                if (string.Equals(name, "HoloMed_UI", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "HoloProjectorBase", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("SliceHandle", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("BloodFlowEmitter", StringComparison.OrdinalIgnoreCase))
                {
                    if (!toDestroy.Contains(t.gameObject))
                    {
                        toDestroy.Add(t.gameObject);
                    }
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

        EditorSceneManager.MarkSceneDirty(activeScene);
        Debug.Log($"[OneClickHeartSetup] Wiped {removedCount} scene UI / ring / stage artifact object(s) (HoloMed_UI, HoloProjectorBase, SliceHandle*, BloodFlowEmitter*).");
    }

    [MenuItem("HoloMed/Clean 3D Heart Stage")]
    public static void CleanHeartStage()
    {
        var activeScene = EditorSceneManager.GetActiveScene();
        GameObject[] roots = activeScene.GetRootGameObjects();

        // 1. Remove any visible SliceHandle spheres or BloodFlowEmitter particle objects
        List<GameObject> strayObjects = new List<GameObject>();
        List<GameObject> slicePlanes = new List<GameObject>();
        foreach (GameObject root in roots)
        {
            if (root == null) continue;
            foreach (Transform t in root.GetComponentsInChildren<Transform>(true))
            {
                if (t == null) continue;
                if (string.Equals(t.name, "SliceHandle", StringComparison.OrdinalIgnoreCase) ||
                    t.name.StartsWith("SliceHandle", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(t.name, "BloodFlowEmitter", StringComparison.OrdinalIgnoreCase) ||
                    t.name.StartsWith("BloodFlowEmitter", StringComparison.OrdinalIgnoreCase))
                {
                    if (!strayObjects.Contains(t.gameObject)) strayObjects.Add(t.gameObject);
                }
                else if (string.Equals(t.name, "SlicePlane", StringComparison.OrdinalIgnoreCase))
                {
                    slicePlanes.Add(t.gameObject);
                }
            }
        }

        for (int i = strayObjects.Count - 1; i >= 0; i--)
        {
            if (strayObjects[i] != null)
            {
                Undo.DestroyObjectImmediate(strayObjects[i]);
            }
        }

        // Deduplicate multiple SlicePlane transforms if any exist and keep one invisible SlicePlane
        Transform primarySlicePlane = slicePlanes.Count > 0 && slicePlanes[0] != null ? slicePlanes[0].transform : null;
        for (int i = slicePlanes.Count - 1; i >= 1; i--)
        {
            if (slicePlanes[i] != null) Undo.DestroyObjectImmediate(slicePlanes[i]);
        }

        GameObject heartObj = GameObject.Find("Heart");
        if (heartObj != null)
        {
            if (primarySlicePlane != null)
            {
                OrganSlicer slicer = heartObj.GetComponent<OrganSlicer>();
                if (slicer != null)
                {
                    slicer.slicePlaneTransform = primarySlicePlane;
                    EditorUtility.SetDirty(slicer);
                }

                VirtualSlicingController vsCtrl = heartObj.GetComponent<VirtualSlicingController>();
                if (vsCtrl != null)
                {
                    SerializedObject so = new SerializedObject(vsCtrl);
                    SerializedProperty prop = so.FindProperty("slicePlaneTransform");
                    if (prop != null)
                    {
                        prop.objectReferenceValue = primarySlicePlane;
                        so.ApplyModifiedPropertiesWithoutUndo();
                    }
                    EditorUtility.SetDirty(vsCtrl);
                }
            }

            // 2. Disable BloodFlowController auto-spawning and runtime emission
            foreach (BloodFlowController bfc in heartObj.GetComponentsInChildren<BloodFlowController>(true))
            {
                if (bfc == null) continue;
                bfc.AutoSpawnEmitter = false;
                bfc.IsActive = false;
                bfc.enabled = false;
                SerializedObject so = new SerializedObject(bfc);
                SerializedProperty emitterProp = so.FindProperty("bloodFlowEmitter");
                if (emitterProp != null)
                {
                    emitterProp.objectReferenceValue = null;
                    so.ApplyModifiedPropertiesWithoutUndo();
                }
                EditorUtility.SetDirty(bfc);
            }

            // Ensure HoloMedBioPhysicsKernel is attached and linked to HeartbeatPulse
            if (!heartObj.TryGetComponent<HoloMedBioPhysicsKernel>(out HoloMedBioPhysicsKernel kernel) || kernel == null)
            {
                kernel = Undo.AddComponent<HoloMedBioPhysicsKernel>(heartObj);
            }
            if (heartObj.TryGetComponent<HeartbeatPulse>(out HeartbeatPulse pulse) && pulse != null)
            {
                pulse.UseBioPhysicsKernel = true;
                SerializedObject pulseSo = new SerializedObject(pulse);
                SerializedProperty kernelProp = pulseSo.FindProperty("bioPhysicsKernel");
                if (kernelProp != null)
                {
                    kernelProp.objectReferenceValue = kernel;
                    pulseSo.ApplyModifiedPropertiesWithoutUndo();
                }
                EditorUtility.SetDirty(pulse);
            }
            EditorUtility.SetDirty(kernel);
        }

        // Disable duplicate port-colliding receivers on legacy SystemController if Heart already owns them
        GameObject sysCtrlObj = GameObject.Find("SystemController");
        if (sysCtrlObj != null && heartObj != null)
        {
            GestureReceiver legacyGr = sysCtrlObj.GetComponent<GestureReceiver>();
            if (legacyGr != null && heartObj.GetComponent<GestureReceiver>() != null)
            {
                legacyGr.enabled = false;
                EditorUtility.SetDirty(legacyGr);
            }
            VoiceCommandReceiver legacyVr = sysCtrlObj.GetComponent<VoiceCommandReceiver>();
            if (legacyVr != null && heartObj.GetComponent<VoiceCommandReceiver>() != null)
            {
                legacyVr.enabled = false;
                EditorUtility.SetDirty(legacyVr);
            }
        }

        if (!Application.isPlaying)
        {
            EditorSceneManager.MarkSceneDirty(activeScene);
        }
        Debug.Log("[OneClickHeartSetup] Cleaned 3D Heart stage (removed SliceHandle/BloodFlowEmitter, disabled BloodFlowController).");
    }

    [MenuItem("HoloMed/1-Click Master Setup")]
    public static void ExecuteMasterSetup()
    {
        Debug.Log("[OneClickHeartSetup] Starting HoloMed 1-Click Master Setup pipeline...");

        // ── 1. Destroy any existing objects from previous runs ────────────
        string[] targetsToDestroy = { "Heart", "Human Heart", "HEART_MOCK", "HoloProjectorLight", "HoloProjectorBase", "HoloMed_UI", "SlicePlane", "SliceHandle", "BloodFlowEmitter" };
        var activeScene = EditorSceneManager.GetActiveScene();
        GameObject[] rootObjects = activeScene.GetRootGameObjects();
        List<GameObject> toDestroy = new List<GameObject>();

        foreach (var root in rootObjects)
        {
            if (root == null) continue;
            foreach (Transform t in root.GetComponentsInChildren<Transform>(true))
            {
                if (t == null) continue;
                foreach (string target in targetsToDestroy)
                {
                    if (string.Equals(t.name, target, StringComparison.OrdinalIgnoreCase) ||
                        t.name.StartsWith(target + " (Clone)"))
                    {
                        if (!toDestroy.Contains(t.gameObject))
                            toDestroy.Add(t.gameObject);
                        break;
                    }
                }
            }
        }

        for (int i = toDestroy.Count - 1; i >= 0; i--)
        {
            if (toDestroy[i] != null)
            {
                Undo.DestroyObjectImmediate(toDestroy[i]);
            }
        }

        foreach (string target in targetsToDestroy)
        {
            GameObject obj;
            while ((obj = GameObject.Find(target)) != null)
            {
                Undo.DestroyObjectImmediate(obj);
            }
        }
        Debug.Log("[OneClickHeartSetup] Destroyed existing Heart and Human Heart objects.");

        // ── 2. Spawn the 'Heart' root and 'Human Heart' child ─────────────
        GameObject heartRoot = new GameObject("Heart");
        heartRoot.transform.position = Vector3.zero;
        heartRoot.transform.rotation = Quaternion.identity;
        heartRoot.transform.localScale = Vector3.one;
        Undo.RegisterCreatedObjectUndo(heartRoot, "Create Heart Root");

        ModelImporter modelImporter = AssetImporter.GetAtPath(ModelPath) as ModelImporter;
        if (modelImporter != null)
        {
            bool needReimport = false;
            if (!modelImporter.isReadable)
            {
                modelImporter.isReadable = true;
                needReimport = true;
            }
            if (modelImporter.indexFormat != ModelImporterIndexFormat.UInt32)
            {
                modelImporter.indexFormat = ModelImporterIndexFormat.UInt32;
                needReimport = true;
            }
            if (needReimport)
            {
                modelImporter.SaveAndReimport();
                Debug.Log($"[OneClickHeartSetup] Configured ModelImporter for '{ModelPath}': isReadable = true, indexFormat = UInt32.");
            }
        }

        GameObject heartAsset = AssetDatabase.LoadAssetAtPath<GameObject>(ModelPath);
        if (heartAsset == null)
        {
            Debug.LogError($"[OneClickHeartSetup] Could not load model asset at '{ModelPath}'.");
            return;
        }

        GameObject heartChild = PrefabUtility.InstantiatePrefab(heartAsset, heartRoot.transform) as GameObject;
        if (heartChild == null)
        {
            heartChild = UnityEngine.Object.Instantiate(heartAsset, heartRoot.transform);
        }

        heartChild.name = "Human Heart";
        heartChild.transform.localPosition = Vector3.zero;
        heartChild.transform.localScale = Vector3.one;
        heartChild.transform.localRotation = Quaternion.identity;
        Undo.RegisterCreatedObjectUndo(heartChild, "Instantiate Human Heart");
        Debug.Log("[OneClickHeartSetup] Spawned 'Heart' root and 'Human Heart' child.");

        // ── 3. Configure and Apply HeartMaterial ──────────────────────────
        // Load the 'HeartMaterial.mat' asset
        Material heartMaterial = AssetDatabase.LoadAssetAtPath<Material>(MaterialPath);
        if (heartMaterial == null)
        {
            string[] matGuids = AssetDatabase.FindAssets("HeartMaterial t:Material");
            if (matGuids.Length > 0)
            {
                string foundMatPath = AssetDatabase.GUIDToAssetPath(matGuids[0]);
                heartMaterial = AssetDatabase.LoadAssetAtPath<Material>(foundMatPath);
            }
        }

        // Ensure its shader is set to 'Universal Render Pipeline/Lit'
        Shader urpLitShader = Shader.Find(UrpShaderName);
        if (urpLitShader == null)
        {
            urpLitShader = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");
        }

        if (heartMaterial == null)
        {
            heartMaterial = new Material(urpLitShader != null ? urpLitShader : Shader.Find("Standard"));
            AssetDatabase.CreateAsset(heartMaterial, MaterialPath);
            Debug.Log($"[OneClickHeartSetup] Created new HeartMaterial asset at '{MaterialPath}'.");
        }
        else
        {
            if (urpLitShader != null && heartMaterial.shader != urpLitShader)
            {
                heartMaterial.shader = urpLitShader;
                Debug.Log($"[OneClickHeartSetup] Ensured shader for '{MaterialPath}' is set to '{urpLitShader.name}'.");
            }
        }

        // Ensure TextureImporter settings for high visual fidelity
        TextureImporter importer = AssetImporter.GetAtPath(TexturePath) as TextureImporter;
        if (importer != null)
        {
            if (importer.maxTextureSize != 4096 || importer.textureCompression != TextureImporterCompression.Uncompressed)
            {
                importer.maxTextureSize = 4096;
                importer.textureCompression = TextureImporterCompression.Uncompressed;
                importer.SaveAndReimport();
                Debug.Log($"[OneClickHeartSetup] Configured TextureImporter for '{TexturePath}': maxTextureSize = 4096, uncompressed.");
            }
        }

        // Assign 'Heart_Diffuse.png' to the Base Map
        Texture2D diffuseTex = AssetDatabase.LoadAssetAtPath<Texture2D>(TexturePath);
        if (diffuseTex == null)
        {
            string[] texGuids = AssetDatabase.FindAssets("Heart_Diffuse t:Texture2D");
            if (texGuids.Length > 0)
            {
                string foundTexPath = AssetDatabase.GUIDToAssetPath(texGuids[0]);
                diffuseTex = AssetDatabase.LoadAssetAtPath<Texture2D>(foundTexPath);
            }
        }

        if (diffuseTex != null)
        {
            if (heartMaterial.HasProperty("_BaseMap"))
            {
                heartMaterial.SetTexture("_BaseMap", diffuseTex);
            }
            if (heartMaterial.HasProperty("_MainTex"))
            {
                heartMaterial.SetTexture("_MainTex", diffuseTex);
            }
            heartMaterial.mainTexture = diffuseTex;

            // Rich anatomical reddish-pink / crimson tint matching the clinical anatomy visualizer
            Color reddishPink = new Color(0.95f, 0.42f, 0.48f, 1.0f);
            if (heartMaterial.HasProperty("_BaseColor"))
            {
                heartMaterial.SetColor("_BaseColor", reddishPink);
            }
            if (heartMaterial.HasProperty("_Color"))
            {
                heartMaterial.SetColor("_Color", reddishPink);
            }
            Debug.Log($"[OneClickHeartSetup] Assigned '{TexturePath}' to Base Map on HeartMaterial.");
        }
        else
        {
            Debug.LogWarning($"[OneClickHeartSetup] Diffuse texture not found at '{TexturePath}'.");
        }

        EditorUtility.SetDirty(heartMaterial);
        AssetDatabase.SaveAssets();

        // Apply this material to the Heart's MeshRenderer
        MeshRenderer[] meshRenderers = heartChild.GetComponentsInChildren<MeshRenderer>(true);
        if (meshRenderers.Length == 0)
        {
            MeshRenderer rootMr = heartChild.GetComponent<MeshRenderer>();
            if (rootMr != null)
            {
                meshRenderers = new MeshRenderer[] { rootMr };
            }
        }

        foreach (MeshRenderer mr in meshRenderers)
        {
            Material[] mats = new Material[mr.sharedMaterials.Length > 0 ? mr.sharedMaterials.Length : 1];
            for (int i = 0; i < mats.Length; i++)
            {
                mats[i] = heartMaterial;
            }
            mr.sharedMaterials = mats;
            EditorUtility.SetDirty(mr);
        }
        Debug.Log($"[OneClickHeartSetup] Applied HeartMaterial to {meshRenderers.Length} Heart MeshRenderer(s).");

        // ── 4. Calculate bounds and fix the pivot point to the bottom base ─
        Renderer[] childRenderers = heartChild.GetComponentsInChildren<Renderer>(true);
        if (childRenderers.Length > 0)
        {
            Bounds combinedBounds = childRenderers[0].bounds;
            for (int i = 1; i < childRenderers.Length; i++)
            {
                combinedBounds.Encapsulate(childRenderers[i].bounds);
            }

            // Shift child localPosition UP so the lowest mesh point sits at parent Y = 0
            float lowestYInParent = combinedBounds.min.y - heartRoot.transform.position.y;
            heartChild.transform.localPosition = new Vector3(
                heartChild.transform.localPosition.x,
                heartChild.transform.localPosition.y - lowestYInParent,
                heartChild.transform.localPosition.z
            );
            Debug.Log($"[OneClickHeartSetup] Fixed pivot point to bottom base (child localPosition: {heartChild.transform.localPosition}).");
        }

        // ── 5. Position the 'Heart' root at (0, -0.5f, 0) ──────────────────
        heartRoot.transform.position = new Vector3(0f, -0.5f, 0f);
        Debug.Log("[OneClickHeartSetup] Positioned 'Heart' root at (0, -0.5, 0).");

        // ── 6. Attach components to the 'Heart' root ─────────────────────
        GestureReceiver gestureReceiver = heartRoot.GetComponent<GestureReceiver>();
        if (gestureReceiver == null)
        {
            gestureReceiver = heartRoot.AddComponent<GestureReceiver>();
            Undo.RegisterCreatedObjectUndo(gestureReceiver, "Add GestureReceiver");
        }
        gestureReceiver.TargetModel = heartRoot.transform;
        EditorUtility.SetDirty(gestureReceiver);

        ModelManipulator modelManipulator = heartRoot.GetComponent<ModelManipulator>();
        if (modelManipulator == null)
        {
            modelManipulator = heartRoot.AddComponent<ModelManipulator>();
            Undo.RegisterCreatedObjectUndo(modelManipulator, "Add ModelManipulator");
        }
        modelManipulator.TargetTransform = heartRoot.transform;
        modelManipulator.targetModel = heartRoot.transform;
        EditorUtility.SetDirty(modelManipulator);

        ModelRotator modelRotator = heartRoot.GetComponent<ModelRotator>();
        if (modelRotator == null)
        {
            modelRotator = heartRoot.AddComponent<ModelRotator>();
            Undo.RegisterCreatedObjectUndo(modelRotator, "Add ModelRotator");
        }
        modelRotator.TargetModel = heartRoot.transform;
        EditorUtility.SetDirty(modelRotator);

        OrganSlicer organSlicer = heartRoot.GetComponent<OrganSlicer>();
        if (organSlicer == null)
        {
            organSlicer = heartRoot.AddComponent<OrganSlicer>();
            Undo.RegisterCreatedObjectUndo(organSlicer, "Add OrganSlicer");
        }

        ExplodedViewController explodedViewController = heartRoot.GetComponent<ExplodedViewController>();
        if (explodedViewController == null)
        {
            explodedViewController = heartRoot.AddComponent<ExplodedViewController>();
            Undo.RegisterCreatedObjectUndo(explodedViewController, "Add ExplodedViewController");
        }
        explodedViewController.TargetModel = heartRoot.transform;
        EditorUtility.SetDirty(explodedViewController);

        VirtualSlicingController virtualSlicingController = heartRoot.GetComponent<VirtualSlicingController>();
        if (virtualSlicingController == null)
        {
            virtualSlicingController = heartRoot.AddComponent<VirtualSlicingController>();
            Undo.RegisterCreatedObjectUndo(virtualSlicingController, "Add VirtualSlicingController");
        }
        virtualSlicingController.TargetModel = heartRoot.transform;
        virtualSlicingController.ResolveReferences();
        EditorUtility.SetDirty(virtualSlicingController);

        // Programmatically spawn an invisible "SlicePlane" GameObject
        GameObject slicePlaneObj = new GameObject("SlicePlane");
        Undo.RegisterCreatedObjectUndo(slicePlaneObj, "Create SlicePlane");
        slicePlaneObj.transform.position = new Vector3(0f, -0.5f, -1.5f);
        slicePlaneObj.transform.rotation = Quaternion.identity;
        EditorUtility.SetDirty(slicePlaneObj);

        // Assign the invisible "SlicePlane" to the OrganSlicer component on the Heart root
        organSlicer.TargetModel = heartRoot.transform;
        organSlicer.slicePlaneTransform = slicePlaneObj.transform;
        organSlicer.targetMaterial = heartMaterial;
        organSlicer.UpdateSlicePlaneShader();
        EditorUtility.SetDirty(organSlicer);
        Debug.Log("[OneClickHeartSetup] Spawned invisible SlicePlane and assigned to OrganSlicer.");

        VoiceCommandReceiver voiceReceiver = heartRoot.GetComponent<VoiceCommandReceiver>();
        if (voiceReceiver == null)
        {
            voiceReceiver = heartRoot.AddComponent<VoiceCommandReceiver>();
            Undo.RegisterCreatedObjectUndo(voiceReceiver, "Add VoiceCommandReceiver");
        }
        // Attach HeartbeatPulse & BloodFlowController (disabled / no auto-spawn by default)
        HeartbeatPulse heartbeatPulse = heartRoot.GetComponent<HeartbeatPulse>();
        if (heartbeatPulse == null)
        {
            heartbeatPulse = heartRoot.AddComponent<HeartbeatPulse>();
            Undo.RegisterCreatedObjectUndo(heartbeatPulse, "Add HeartbeatPulse");
        }
        heartbeatPulse.TargetTransform = heartChild.transform;
        heartbeatPulse.enabled = true;
        EditorUtility.SetDirty(heartbeatPulse);

        BloodFlowController bloodFlowController = heartRoot.GetComponent<BloodFlowController>();
        if (bloodFlowController == null)
        {
            bloodFlowController = heartRoot.AddComponent<BloodFlowController>();
            Undo.RegisterCreatedObjectUndo(bloodFlowController, "Add BloodFlowController");
        }
        bloodFlowController.HeartPulse = heartbeatPulse;
        bloodFlowController.AutoSpawnEmitter = false;
        bloodFlowController.IsActive = false;
        bloodFlowController.enabled = false;
        EditorUtility.SetDirty(bloodFlowController);

        Debug.Log("[OneClickHeartSetup] Attached GestureReceiver, ModelManipulator, OrganSlicer, VoiceCommandReceiver, HeartbeatPulse (BloodFlowController standby/off).");

        // ── 7. Destroy MouseRotator completely & disable HologramController ─
        MouseRotator[] existingMouseRotators = heartRoot.GetComponentsInChildren<MouseRotator>(true);
        foreach (MouseRotator mr in existingMouseRotators)
        {
            if (mr != null)
            {
                mr.enabled = false;
                EditorUtility.SetDirty(mr);
                Undo.DestroyObjectImmediate(mr);
            }
        }

        HologramController[] existingHoloControllers = UnityEngine.Object.FindObjectsByType<HologramController>();
        foreach (var hc in existingHoloControllers)
        {
            if (hc != null)
            {
                hc.enabled = false;
                EditorUtility.SetDirty(hc);
            }
        }
        Debug.Log("[OneClickHeartSetup] Destroyed MouseRotator and disabled HologramController components.");

        // ── 8. Enable GestureReceiver, ModelRotator, ModelManipulator, OrganSlicer, and Phase 2/3 Controllers ──
        gestureReceiver.enabled = true;
        modelRotator.enabled = true;
        modelManipulator.enabled = true;
        organSlicer.enabled = true;
        explodedViewController.enabled = true;
        virtualSlicingController.enabled = true;
        EditorUtility.SetDirty(gestureReceiver);
        EditorUtility.SetDirty(modelRotator);
        EditorUtility.SetDirty(modelManipulator);
        EditorUtility.SetDirty(organSlicer);
        EditorUtility.SetDirty(explodedViewController);
        EditorUtility.SetDirty(virtualSlicingController);

        // ── 9. Enable VoiceCommandReceiver & Wire ULTRON Nervous System ──
        voiceReceiver.enabled = true;
        voiceReceiver.port = 5053;
        voiceReceiver.targetRoot = heartRoot.transform;
        voiceReceiver.organSlicer = organSlicer;

        while (voiceReceiver.OnResetModel.GetPersistentEventCount() > 0)
            UnityEventTools.RemovePersistentListener(voiceReceiver.OnResetModel, 0);

        UnityEventTools.AddPersistentListener(voiceReceiver.OnResetModel, modelManipulator.ResetTransform);
        UnityEventTools.AddPersistentListener(voiceReceiver.OnResetModel, modelRotator.ResetRotation);
        UnityEventTools.AddPersistentListener(voiceReceiver.OnResetModel, explodedViewController.ResetAll);
        UnityEventTools.AddPersistentListener(voiceReceiver.OnResetModel, virtualSlicingController.ResetSlicing);
        voiceReceiver.OnResetModel.AddListener(modelManipulator.ResetTransform);
        voiceReceiver.OnResetModel.AddListener(modelRotator.ResetRotation);
        voiceReceiver.OnResetModel.AddListener(explodedViewController.ResetAll);
        voiceReceiver.OnResetModel.AddListener(virtualSlicingController.ResetSlicing);

        EditorUtility.SetDirty(voiceReceiver);
        Debug.Log("[OneClickHeartSetup] Enabled VoiceCommandReceiver on Port 5053 and wired OnResetModel across all subsystem controllers.");

        // ── 10. Wire GestureReceiver UnityEvents directly ─────────────────
        modelManipulator.TargetTransform = heartRoot.transform;
        modelManipulator.Rotator = modelRotator;
        EditorUtility.SetDirty(modelManipulator);

        while (gestureReceiver.OnRotateEvent.GetPersistentEventCount() > 0)
            UnityEventTools.RemovePersistentListener(gestureReceiver.OnRotateEvent, 0);
        while (gestureReceiver.OnZoomEvent.GetPersistentEventCount() > 0)
            UnityEventTools.RemovePersistentListener(gestureReceiver.OnZoomEvent, 0);
        while (gestureReceiver.OnPanEvent.GetPersistentEventCount() > 0)
            UnityEventTools.RemovePersistentListener(gestureReceiver.OnPanEvent, 0);
        while (gestureReceiver.OnSliceEvent.GetPersistentEventCount() > 0)
            UnityEventTools.RemovePersistentListener(gestureReceiver.OnSliceEvent, 0);
        while (gestureReceiver.OnPinchEvent.GetPersistentEventCount() > 0)
            UnityEventTools.RemovePersistentListener(gestureReceiver.OnPinchEvent, 0);

        // Wire UnityEvents directly to ModelRotator (Slerp smoothing), ModelManipulator, and OrganSlicer
        UnityEventTools.AddPersistentListener<float, float>(gestureReceiver.OnRotateEvent, modelRotator.Rotate);
        UnityEventTools.AddPersistentListener<float>(gestureReceiver.OnZoomEvent, modelManipulator.Zoom);
        UnityEventTools.AddPersistentListener<float, float>(gestureReceiver.OnPanEvent, modelManipulator.Move);
        UnityEventTools.AddPersistentListener(gestureReceiver.OnSliceEvent, organSlicer.ToggleSlice);

        // Wire runtime delegates and component references
        gestureReceiver.TargetModel = heartRoot.transform;
        gestureReceiver.Manipulator = modelManipulator;
        gestureReceiver.Slicer = organSlicer;
        gestureReceiver.Rotator = modelRotator;
        gestureReceiver.WireCategory1Pipeline(modelManipulator, organSlicer, modelRotator);

        EditorUtility.SetDirty(gestureReceiver);
        Debug.Log("[OneClickHeartSetup] Wired GestureReceiver UnityEvents to ModelRotator (Slerp Rotate), ModelManipulator (Zoom, Move) and OrganSlicer (ToggleSlice, ExecuteSlice).");

        // ── 11. Configure the Main Camera ──────────────────────────────────
        GameObject mainCameraObj = GameObject.Find("Main Camera");
        if (mainCameraObj == null && Camera.main != null)
        {
            mainCameraObj = Camera.main.gameObject;
        }

        if (mainCameraObj != null)
        {
            Undo.RecordObject(mainCameraObj.transform, "Position Main Camera");
            mainCameraObj.transform.position = new Vector3(0f, 0f, -1.5f);
            mainCameraObj.transform.LookAt(Vector3.zero);

            Camera cam = mainCameraObj.GetComponent<Camera>();
            if (cam != null)
            {
                Undo.RecordObject(cam, "Configure Camera Visuals");
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = new Color(0.01f, 0.015f, 0.03f);
                EditorUtility.SetDirty(cam);
            }

            EditorUtility.SetDirty(mainCameraObj);
            Debug.Log("[OneClickHeartSetup] Configured Main Camera: solid deep navy void background, positioned at (0, 0, -1.5).");
        }
        else
        {
            Debug.LogWarning("[OneClickHeartSetup] Main Camera not found in the scene.");
        }

        // ── 12. Configure Holographic Lighting ────────────────────────────
        // 12a. Find existing Directional Light, lower intensity to 0.5, tint pale blue
        Light dirLight = null;
        GameObject dirLightObj = GameObject.Find("Directional Light");
        if (dirLightObj != null)
        {
            dirLight = dirLightObj.GetComponent<Light>();
        }
        if (dirLight == null)
        {
            foreach (var light in GameObject.FindObjectsByType<Light>())
            {
                if (light.type == LightType.Directional)
                {
                    dirLight = light;
                    break;
                }
            }
        }

        if (dirLight != null)
        {
            Undo.RecordObject(dirLight, "Update Directional Light");
            dirLight.intensity = 0.5f;
            dirLight.color = new Color(0.75f, 0.85f, 1.0f); // Pale blue tint
            EditorUtility.SetDirty(dirLight);
            Debug.Log("[OneClickHeartSetup] Updated Directional Light: intensity = 0.5, color = pale blue.");
        }
        else
        {
            Debug.LogWarning("[OneClickHeartSetup] Directional Light not found in the scene.");
        }

        // 12b. Create HoloProjectorLight at (0, -3.0, 0) pointing straight UP as a Spot light
        GameObject projectorLightObj = new GameObject("HoloProjectorLight");
        Undo.RegisterCreatedObjectUndo(projectorLightObj, "Create HoloProjectorLight");
        projectorLightObj.transform.position = new Vector3(0f, -3.0f, 0f);
        projectorLightObj.transform.rotation = Quaternion.Euler(-90f, 0f, 0f);

        Light projectorLight = projectorLightObj.AddComponent<Light>();
        projectorLight.type = LightType.Spot;
        projectorLight.spotAngle = 60f;
        projectorLight.color = Color.cyan;
        projectorLight.intensity = 3.5f;
        projectorLight.range = 10f;

        EditorUtility.SetDirty(projectorLightObj);
        Debug.Log("[OneClickHeartSetup] Created HoloProjectorLight at (0, -3.0, 0) pointing UP.");

        // Save scene & refresh assets
        if (!Application.isPlaying)
        {
            EditorSceneManager.MarkSceneDirty(EditorSceneManager.GetActiveScene());
        }
        AssetDatabase.SaveAssets();
        AssetDatabase.Refresh();

        Debug.Log("[OneClickHeartSetup] ✔ HoloMed 1-Click Master Setup completed successfully!");
    }
}
