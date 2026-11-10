using System;
using System.Collections.Generic;
using BBI.Unity.Game;
using Unity.Entities;
using UnityEngine;

namespace ShipbreakerCoop
{
    internal struct Candidate
    {
        public float D;
        public int I;
        public int J;
    }

    internal struct TableEntry
    {
        public uint NetId;
        public ulong ShipMemberId;
        public Vector3 Position;
    }

    /// <summary>
    /// Maps network ids to ship parts. The host hands out ids; clients learn them from the ship table
    /// (matched by the game's ShipMemberID plus position) and from split messages (matched by fragment centre).
    /// </summary>
    internal static class NetRegistry
    {
        private static readonly Dictionary<uint, StructurePart> sById = new Dictionary<uint, StructurePart>(4096);
        private static readonly Dictionary<int, uint> sByInstance = new Dictionary<int, uint>(4096);
        private static uint sNextId = 1;
        private static readonly HashSet<uint> sEverAssigned = new HashSet<uint>();

        public static bool Active { get; private set; }

        public static int Count => sById.Count;

        public static void Clear()
        {
            sById.Clear();
            sByInstance.Clear();
            sEverAssigned.Clear();
            sNextId = 1;
            Active = false;
        }

        public static void Activate()
        {
            Active = true;
        }

        public static uint NewId()
        {
            return sNextId++;
        }

        public static void Assign(StructurePart part, uint id)
        {
            if (part == null || id == 0)
            {
                return;
            }
            if (sById.TryGetValue(id, out StructurePart old) && old != null && old != part)
            {
                sByInstance.Remove(old.GetInstanceID());
            }
            sById[id] = part;
            sByInstance[part.GetInstanceID()] = id;
            sEverAssigned.Add(id);
            if (id >= sNextId)
            {
                sNextId = id + 1;
            }
        }

        public static void Retire(StructurePart part)
        {
            if (part == null)
            {
                return;
            }
            int inst = part.GetInstanceID();
            if (sByInstance.TryGetValue(inst, out uint id))
            {
                sByInstance.Remove(inst);
                if (sById.TryGetValue(id, out StructurePart cur) && cur == part)
                {
                    sById.Remove(id);
                }
            }
        }

        public static void RemoveId(uint id)
        {
            if (sById.TryGetValue(id, out StructurePart part))
            {
                sById.Remove(id);
                if (!ReferenceEquals(part, null))
                {
                    sByInstance.Remove(part.GetInstanceID());
                }
            }
        }

        /// <summary>
        /// True if this id was ever given to a part here. A message about an id we never had refers to a
        /// piece whose split hasn't happened here yet; one we had but lost refers to a piece that's gone.
        /// </summary>
        public static bool WasEverKnown(uint id)
        {
            return sEverAssigned.Contains(id);
        }

        /// <summary>
        /// Looks a part up by id. A part the game has destroyed counts as missing, but its record stays until
        /// CollectDestroyed takes it. On the host that collection is what tells everyone else the part is gone,
        /// so a lookup must never remove the record first. (It used to: any lookup between the part being
        /// destroyed and the next collection lost the announcement, and friends kept seeing cut points they
        /// had already melted.)
        /// </summary>
        public static bool TryGetPart(uint id, out StructurePart part)
        {
            if (sById.TryGetValue(id, out part) && part != null)
            {
                return true;
            }
            part = null;
            return false;
        }

        public static bool TryGetId(StructurePart part, out uint id)
        {
            id = 0;
            if (part == null)
            {
                return false;
            }
            return sByInstance.TryGetValue(part.GetInstanceID(), out id);
        }

        /// <summary>Find a part with a network id that moves with this body (a direct child of it).</summary>
        public static bool TryFindTrackedPart(Rigidbody body, out StructurePart part, out uint id)
        {
            part = null;
            id = 0;
            if (body == null)
            {
                return false;
            }
            Transform t = body.transform;
            int n = Mathf.Min(t.childCount, 256);
            for (int i = 0; i < n; i++)
            {
                StructurePart p = t.GetChild(i).GetComponent<StructurePart>();
                if (p != null && TryGetId(p, out id))
                {
                    part = p;
                    return true;
                }
            }
            StructurePart own = body.GetComponent<StructurePart>();
            if (own != null && TryGetId(own, out id))
            {
                part = own;
                return true;
            }
            return false;
        }

        /// <summary>
        /// Collect (and forget) the ids whose part has been destroyed since the last call. The host sends the
        /// result to everyone; clients call it only to keep the registry tidy.
        /// </summary>
        public static void CollectDestroyed(List<uint> into)
        {
            foreach (KeyValuePair<uint, StructurePart> kv in sById)
            {
                if (kv.Value == null)
                {
                    into.Add(kv.Key);
                }
            }
            foreach (uint id in into)
            {
                RemoveId(id);
            }
        }

        public static bool IsShipPart(EntityManager em, StructurePart part, out ulong shipMemberId)
        {
            shipMemberId = 0;
            if (part == null || !part.isActiveAndEnabled)
            {
                return false;
            }
            if (!GameInfo.TryGetEntity(part, out Entity e))
            {
                return false;
            }
            if (!em.HasComponent<ShipMemberComponent>(e) || !em.HasComponent<ShipMemberID>(e))
            {
                return false;
            }
            if (em.HasComponent<PendingDestruction>(e))
            {
                return false;
            }
            shipMemberId = em.GetComponentData<ShipMemberID>(e).Value.Value;
            return true;
        }

        /// <summary>Host: give every current ship part an id (keeps existing ids) and return the table.</summary>
        public static List<TableEntry> RegisterAllAndBuildTable()
        {
            var table = new List<TableEntry>(4096);
            if (!GameInfo.HasWorld)
            {
                return table;
            }
            EntityManager em = GameInfo.EM;
            StructurePart[] parts = UnityEngine.Object.FindObjectsOfType<StructurePart>();
            foreach (StructurePart part in parts)
            {
                if (!IsShipPart(em, part, out ulong smid))
                {
                    continue;
                }
                if (!TryGetId(part, out uint id))
                {
                    id = NewId();
                    Assign(part, id);
                }
                table.Add(new TableEntry { NetId = id, ShipMemberId = smid, Position = part.transform.position });
            }
            Active = true;
            return table;
        }

        /// <summary>
        /// Client: after loading the host's ship, pair local parts with the host's table.
        /// Parts share a ShipMemberID after being cut, so ties are broken by position (the snapshot restores exact positions).
        /// </summary>
        public static void MatchFromTable(List<TableEntry> table, out int matched, out int localTotal, out float worstError)
        {
            sById.Clear();
            sByInstance.Clear();
            matched = 0;
            localTotal = 0;
            worstError = 0f;
            if (!GameInfo.HasWorld)
            {
                return;
            }
            EntityManager em = GameInfo.EM;
            var hostGroups = new Dictionary<ulong, List<TableEntry>>(table.Count);
            foreach (TableEntry e in table)
            {
                if (!hostGroups.TryGetValue(e.ShipMemberId, out List<TableEntry> list))
                {
                    list = new List<TableEntry>(1);
                    hostGroups[e.ShipMemberId] = list;
                }
                list.Add(e);
            }
            var localGroups = new Dictionary<ulong, List<StructurePart>>(table.Count);
            foreach (StructurePart part in UnityEngine.Object.FindObjectsOfType<StructurePart>())
            {
                if (!IsShipPart(em, part, out ulong smid))
                {
                    continue;
                }
                localTotal++;
                if (!localGroups.TryGetValue(smid, out List<StructurePart> list))
                {
                    list = new List<StructurePart>(1);
                    localGroups[smid] = list;
                }
                list.Add(part);
            }
            uint maxId = 0;
            foreach (KeyValuePair<ulong, List<StructurePart>> kv in localGroups)
            {
                if (!hostGroups.TryGetValue(kv.Key, out List<TableEntry> hostList))
                {
                    continue;
                }
                List<StructurePart> locals = kv.Value;
                if (locals.Count == 1 && hostList.Count == 1)
                {
                    Assign(locals[0], hostList[0].NetId);
                    worstError = Mathf.Max(worstError, Vector3.Distance(locals[0].transform.position, hostList[0].Position));
                    matched++;
                    maxId = Math.Max(maxId, hostList[0].NetId);
                    continue;
                }
                // Pair by nearest position: build all candidate pairs once, sort, then take the closest free ones.
                var lp = new Vector3[locals.Count];
                for (int i = 0; i < lp.Length; i++)
                {
                    lp[i] = locals[i].transform.position;
                }
                var cand = new List<Candidate>(locals.Count * hostList.Count);
                for (int i = 0; i < lp.Length; i++)
                {
                    for (int j = 0; j < hostList.Count; j++)
                    {
                        cand.Add(new Candidate { D = (lp[i] - hostList[j].Position).sqrMagnitude, I = i, J = j });
                    }
                }
                cand.Sort((a, b) => a.D.CompareTo(b.D));
                var usedHost = new bool[hostList.Count];
                var usedLocal = new bool[locals.Count];
                foreach (Candidate c in cand)
                {
                    if (usedLocal[c.I] || usedHost[c.J])
                    {
                        continue;
                    }
                    usedLocal[c.I] = true;
                    usedHost[c.J] = true;
                    Assign(locals[c.I], hostList[c.J].NetId);
                    worstError = Mathf.Max(worstError, Mathf.Sqrt(c.D));
                    maxId = Math.Max(maxId, hostList[c.J].NetId);
                    matched++;
                }
            }
            sNextId = maxId + 1;
            Active = true;
        }
    }
}
