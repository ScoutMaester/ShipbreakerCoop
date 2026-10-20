using System;
using BBI.Unity.Game;
using Unity.Entities;
using UnityEngine;

namespace ShipbreakerCoop
{
    /// <summary>Read-only helpers for querying the game's state safely.</summary>
    internal static class GameInfo
    {
        public static bool HasWorld => World.DefaultGameObjectInjectionWorld != null && World.DefaultGameObjectInjectionWorld.IsCreated;

        public static EntityManager EM => World.DefaultGameObjectInjectionWorld.EntityManager;

        public static GameSession.GameState State => GameSession.CurrentGameState;

        public static bool InGameplay => GameSession.CurrentGameState == GameSession.GameState.Gameplay;

        public static bool IsFreePlay => GameSession.CurrentSessionType == GameSession.SessionType.FreeMode;

        /// <summary>True while the player is in a salvage bay (gameplay or paused in it).</summary>
        public static bool InBay
        {
            get
            {
                var state = GameSession.CurrentGameState;
                // GameOver = the death screen; the player is still in the bay and respawns there.
                if (state != GameSession.GameState.Gameplay && state != GameSession.GameState.Paused && state != GameSession.GameState.NIS &&
                    state != GameSession.GameState.GameOver)
                {
                    return false;
                }
                ModuleService ms = ModuleService.Instance;
                return ms != null && ms.CurrentSpawnPoint != null;
            }
        }

        public static bool ShipReady
        {
            get
            {
                ModuleService ms = ModuleService.Instance;
                if (ms == null || ms.CurrentShipPreview == null)
                {
                    return false;
                }
                if (ms.ShipSpawningInProgress || ms.ShipDespawningInProgress)
                {
                    return false;
                }
                try
                {
                    return ShipSpawnSystem.IsShipSpawned() && !ShipSpawnSystem.IsShipSpawning();
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        public static bool ShipBusy
        {
            get
            {
                ModuleService ms = ModuleService.Instance;
                if (ms == null)
                {
                    return false;
                }
                return ms.ShipSpawningInProgress || ms.ShipDespawningInProgress;
            }
        }

        public static Transform LocalPlayer
        {
            get
            {
                if (!HasWorld)
                {
                    return null;
                }
                try
                {
                    if (SingletonUtilSystem.TryGetComponentObjectOnSingletonEntity<SingletonLocalPlayer, Transform>(out Transform t))
                    {
                        return t;
                    }
                }
                catch (Exception)
                {
                }
                return null;
            }
        }

        public static Camera MainCamera => LynxCameraController.MainCamera;

        public static bool TryGetEntity(StructurePart part, out Entity entity)
        {
            entity = Entity.Null;
            if (part == null || !HasWorld)
            {
                return false;
            }
            try
            {
                if (part.TryGetEntity(out EntityManager em, out entity))
                {
                    return em.Exists(entity);
                }
            }
            catch (Exception)
            {
            }
            return false;
        }

        /// <summary>The PhysX body that moves this part (the part's HierarchyParent), or null.</summary>
        public static Rigidbody BodyOf(StructurePart part)
        {
            if (part == null)
            {
                return null;
            }
            Transform parent = part.transform.parent;
            if (parent != null)
            {
                Rigidbody rb = parent.GetComponent<Rigidbody>();
                if (rb != null)
                {
                    return rb;
                }
            }
            return part.GetComponentInParent<Rigidbody>();
        }

        public static StructurePart PartOfEntity(Entity entity)
        {
            if (!HasWorld)
            {
                return null;
            }
            EntityManager em = EM;
            if (!em.Exists(entity) || !em.HasComponent<StructurePart>(entity))
            {
                return null;
            }
            return em.GetComponentObject<StructurePart>(entity);
        }

        public static string Describe(StructurePart part)
        {
            return part == null ? "<null>" : part.name;
        }
    }
}
