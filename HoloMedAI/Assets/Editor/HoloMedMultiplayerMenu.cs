using HoloMedAI.Anatomy;
using HoloMedAI.Networking;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace HoloMedAI.EditorTools
{
    /// <summary>
    /// HoloMed AI - Zero-Clutter Editor Menu for Live Doctor-Student Multiplayer Sync
    /// File: Assets/Editor/HoloMedMultiplayerMenu.cs
    ///
    /// Menu Items under HoloMed/Multiplayer Sync/:
    /// - Setup Multiplayer Sync on Heart (Edit Mode)
    /// - Start as Doctor (Host) (Play Mode)
    /// - Join as Student (Auto-Discover LAN) (Play Mode)
    /// - Connect to Localhost (127.0.0.1 Test) (Play Mode)
    /// - Run Loopback Sync Self-Test (Play Mode)
    /// - Disconnect Multiplayer (Play Mode)
    /// </summary>
    public static class HoloMedMultiplayerMenu
    {
        [MenuItem("HoloMed/Multiplayer Sync/Setup Multiplayer Sync on Heart", false, 40)]
        public static void SetupMultiplayerSyncOnHeart()
        {
            if (Application.isPlaying)
            {
                Debug.LogWarning("[HoloMedMultiplayerMenu] Exit Play Mode before running Setup Multiplayer Sync on Heart.");
                return;
            }

            GameObject heartObj = GameObject.Find("Heart");
            if (heartObj == null)
            {
                Debug.LogWarning("[HoloMedMultiplayerMenu] Could not find GameObject named 'Heart' in active scene.");
                return;
            }

            if (!heartObj.TryGetComponent<MeshKnifeSlicer>(out MeshKnifeSlicer slicer) || slicer == null)
            {
                slicer = Undo.AddComponent<MeshKnifeSlicer>(heartObj);
            }
            slicer.enabled = true;
            slicer.TargetModel = heartObj.transform;
            EditorUtility.SetDirty(slicer);

            if (!heartObj.TryGetComponent<SlicedPieceController>(out SlicedPieceController pieceCtrl) || pieceCtrl == null)
            {
                pieceCtrl = Undo.AddComponent<SlicedPieceController>(heartObj);
            }
            pieceCtrl.enabled = true;
            pieceCtrl.KnifeSlicer = slicer;
            EditorUtility.SetDirty(pieceCtrl);

            if (!heartObj.TryGetComponent<HoloMedBioPhysicsKernel>(out HoloMedBioPhysicsKernel bioKernel) || bioKernel == null)
            {
                bioKernel = Undo.AddComponent<HoloMedBioPhysicsKernel>(heartObj);
            }
            bioKernel.enabled = true;
            EditorUtility.SetDirty(bioKernel);

            if (!heartObj.TryGetComponent<NetworkHoloSync>(out NetworkHoloSync netSync) || netSync == null)
            {
                netSync = Undo.AddComponent<NetworkHoloSync>(heartObj);
            }
            netSync.enabled = true;
            netSync.WireSceneReferences(heartObj.transform, slicer, pieceCtrl, bioKernel);
            EditorUtility.SetDirty(netSync);

            EditorUtility.SetDirty(heartObj);
            EditorSceneManager.MarkSceneDirty(EditorSceneManager.GetActiveScene());

            Debug.Log("<color=#00FFB4>[HoloMedMultiplayerMenu]</color> Attached and wired NetworkHoloSync, MeshKnifeSlicer, SlicedPieceController, and HoloMedBioPhysicsKernel on Heart.");
        }

        [MenuItem("HoloMed/Multiplayer Sync/Start as Doctor (Host)", false, 41)]
        public static void StartAsDoctorHost()
        {
            if (!Application.isPlaying)
            {
                Debug.LogWarning("[HoloMedMultiplayerMenu] Start as Doctor (Host) runs in Play Mode.");
                return;
            }

            NetworkHoloSync netSync = ResolveOrAttachSync();
            netSync?.StartDoctorHost();
        }

        [MenuItem("HoloMed/Multiplayer Sync/Join as Student (Auto-Discover LAN)", false, 42)]
        public static void JoinAsStudentAutoDiscover()
        {
            if (!Application.isPlaying)
            {
                Debug.LogWarning("[HoloMedMultiplayerMenu] Join as Student (Auto-Discover LAN) runs in Play Mode.");
                return;
            }

            NetworkHoloSync netSync = ResolveOrAttachSync();
            netSync?.StartStudentAutoDiscover();
        }

        [MenuItem("HoloMed/Multiplayer Sync/Connect to Localhost (127.0.0.1 Test)", false, 43)]
        public static void ConnectToLocalhostTest()
        {
            if (!Application.isPlaying)
            {
                Debug.LogWarning("[HoloMedMultiplayerMenu] Connect to Localhost runs in Play Mode.");
                return;
            }

            NetworkHoloSync netSync = ResolveOrAttachSync();
            netSync?.ConnectToHostIp("127.0.0.1");
        }

        [MenuItem("HoloMed/Multiplayer Sync/Run Loopback Sync Self-Test", false, 44)]
        public static void RunLoopbackSelfTestMenu()
        {
            if (!Application.isPlaying)
            {
                Debug.LogWarning("[HoloMedMultiplayerMenu] Run Loopback Sync Self-Test runs in Play Mode.");
                return;
            }

            NetworkHoloSync netSync = ResolveOrAttachSync();
            netSync?.StartLoopbackSelfTest();
        }

        [MenuItem("HoloMed/Multiplayer Sync/Disconnect Multiplayer", false, 45)]
        public static void DisconnectMultiplayer()
        {
            if (!Application.isPlaying)
            {
                Debug.LogWarning("[HoloMedMultiplayerMenu] Disconnect Multiplayer runs in Play Mode.");
                return;
            }

            NetworkHoloSync netSync = Object.FindAnyObjectByType<NetworkHoloSync>();
            if (netSync != null)
            {
                netSync.Disconnect();
            }
            else
            {
                Debug.LogWarning("[HoloMedMultiplayerMenu] No NetworkHoloSync component active in scene.");
            }
        }

        private static NetworkHoloSync ResolveOrAttachSync()
        {
            NetworkHoloSync existing = NetworkHoloSync.Instance ?? Object.FindAnyObjectByType<NetworkHoloSync>();
            if (existing != null)
            {
                existing.WireSceneReferences(existing.targetOrgan);
                return existing;
            }

            GameObject heartObj = GameObject.Find("Heart");
            if (heartObj == null)
            {
                MeshKnifeSlicer slicer = Object.FindAnyObjectByType<MeshKnifeSlicer>();
                if (slicer != null) heartObj = slicer.gameObject;
            }
            if (heartObj == null)
            {
                Debug.LogError("[HoloMedMultiplayerMenu] Could not find Heart GameObject to attach NetworkHoloSync.");
                return null;
            }

            NetworkHoloSync added = heartObj.AddComponent<NetworkHoloSync>();
            added.WireSceneReferences(heartObj.transform);
            return added;
        }
    }
}
