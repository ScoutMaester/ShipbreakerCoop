using System;
using System.IO;
using System.Reflection;
using BBI.Unity.Game;
using UnityEngine;

namespace ShipbreakerCoop
{
    /// <summary>
    /// A SplitInfo expressed in a part's local space, so it can be replayed on another machine
    /// where the part sits at a (slightly) different world position.
    /// </summary>
    internal sealed class SplitData
    {
        public Vector3[] PlanePoints;
        public Vector3[] PlaneNormals;
        public Vector3[] Tangents;
        public float Gap;
        public Vector3 SplitPoint;
        public float SplitForce;
        public byte SplitForceMode;
        public float ImpactForce;
        public byte ImpactForceMode;
        public Vector3 ImpactDirection;
        public float VapPreMass;
        public float VapPreMassPercent;
        public float VapPostVolume;
        public float VapPostMass;

        private static FieldInfo sVapPreMass;
        private static FieldInfo sVapPreMassPercent;
        private static FieldInfo sVapPostVolume;
        private static FieldInfo sVapPostMass;

        public static SplitData FromWorld(SplitInfo info, Transform t)
        {
            var d = new SplitData();
            Vector3 scale = t.lossyScale;
            Quaternion invRot = Quaternion.Inverse(t.rotation);
            int n = info.Planes?.Length ?? 0;
            d.PlanePoints = new Vector3[n];
            d.PlaneNormals = new Vector3[n];
            for (int i = 0; i < n; i++)
            {
                Plane p = info.Planes[i];
                Vector3 worldPoint = -p.normal * p.distance;
                d.PlanePoints[i] = t.InverseTransformPoint(worldPoint);
                d.PlaneNormals[i] = Vector3.Scale(scale, invRot * p.normal).normalized;
            }
            int tn = info.Tangents?.Length ?? 0;
            d.Tangents = info.Tangents == null ? null : new Vector3[tn];
            for (int i = 0; i < tn; i++)
            {
                d.Tangents[i] = t.InverseTransformVector(info.Tangents[i]).normalized;
            }
            d.Gap = info.SplitGap;
            d.SplitPoint = t.InverseTransformPoint(info.SplitPoint);
            d.SplitForce = info.SplitForce.Force;
            d.SplitForceMode = (byte)info.SplitForce.ForceMode;
            d.ImpactForce = info.ImpactForce.Force;
            d.ImpactForceMode = (byte)info.ImpactForce.ForceMode;
            d.ImpactDirection = t.InverseTransformDirection(info.ImpactDirection);
            d.VapPreMass = info.VaporizationInfo.PreSplitVaporizationMass;
            d.VapPreMassPercent = info.VaporizationInfo.PreSplitVaporizationMassPercent;
            d.VapPostVolume = info.VaporizationInfo.PostSplitVaporizationVolume;
            d.VapPostMass = info.VaporizationInfo.PostSplitVaporizationMass;
            return d;
        }

        public SplitInfo ToWorld(Transform t)
        {
            Vector3 scale = t.lossyScale;
            var invScale = new Vector3(SafeInv(scale.x), SafeInv(scale.y), SafeInv(scale.z));
            var planes = new Plane[PlanePoints.Length];
            for (int i = 0; i < planes.Length; i++)
            {
                Vector3 n = (t.rotation * Vector3.Scale(PlaneNormals[i], invScale)).normalized;
                Vector3 p = t.TransformPoint(PlanePoints[i]);
                planes[i] = new Plane(n, p);
            }
            Vector3[] tangents = null;
            if (Tangents != null)
            {
                tangents = new Vector3[Tangents.Length];
                for (int i = 0; i < tangents.Length; i++)
                {
                    tangents[i] = t.TransformVector(Tangents[i]).normalized;
                }
            }
            return new SplitInfo(
                planes,
                Gap,
                t.TransformPoint(SplitPoint),
                new ForceInfo(SplitForce, (ForceMode)SplitForceMode),
                new ForceInfo(ImpactForce, (ForceMode)ImpactForceMode),
                t.TransformDirection(ImpactDirection),
                MakeVaporization(),
                tangents);
        }

        private static float SafeInv(float v)
        {
            return Mathf.Abs(v) < 1e-6f ? 1f : 1f / v;
        }

        private VaporizationInfo MakeVaporization()
        {
            if (sVapPreMass == null)
            {
                Type ty = typeof(VaporizationInfo);
                const BindingFlags bf = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                sVapPreMass = ty.GetField("m_PreSplitVaporizationMass", bf);
                sVapPreMassPercent = ty.GetField("m_PreSplitVaporizationMassPercent", bf);
                sVapPostVolume = ty.GetField("m_PostSplitVaporizationVolume", bf);
                sVapPostMass = ty.GetField("m_PostSplitVaporizationMass", bf);
            }
            object boxed = VaporizationInfo.None;
            sVapPreMass?.SetValue(boxed, VapPreMass);
            sVapPreMassPercent?.SetValue(boxed, VapPreMassPercent);
            sVapPostVolume?.SetValue(boxed, VapPostVolume);
            sVapPostMass?.SetValue(boxed, VapPostMass);
            return (VaporizationInfo)boxed;
        }

        public void Write(BinaryWriter w)
        {
            w.Write((byte)PlanePoints.Length);
            for (int i = 0; i < PlanePoints.Length; i++)
            {
                w.Write(PlanePoints[i]);
                w.Write(PlaneNormals[i]);
            }
            if (Tangents == null)
            {
                w.Write((short)-1);
            }
            else
            {
                w.Write((short)Tangents.Length);
                foreach (Vector3 t in Tangents)
                {
                    w.Write(t);
                }
            }
            w.Write(Gap);
            w.Write(SplitPoint);
            w.Write(SplitForce);
            w.Write(SplitForceMode);
            w.Write(ImpactForce);
            w.Write(ImpactForceMode);
            w.Write(ImpactDirection);
            w.Write(VapPreMass);
            w.Write(VapPreMassPercent);
            w.Write(VapPostVolume);
            w.Write(VapPostMass);
        }

        public static SplitData Read(BinaryReader r)
        {
            var d = new SplitData();
            int n = r.ReadByte();
            d.PlanePoints = new Vector3[n];
            d.PlaneNormals = new Vector3[n];
            for (int i = 0; i < n; i++)
            {
                d.PlanePoints[i] = r.ReadVector3();
                d.PlaneNormals[i] = r.ReadVector3();
            }
            short tn = r.ReadInt16();
            if (tn >= 0)
            {
                d.Tangents = new Vector3[tn];
                for (int i = 0; i < tn; i++)
                {
                    d.Tangents[i] = r.ReadVector3();
                }
            }
            d.Gap = r.ReadSingle();
            d.SplitPoint = r.ReadVector3();
            d.SplitForce = r.ReadSingle();
            d.SplitForceMode = r.ReadByte();
            d.ImpactForce = r.ReadSingle();
            d.ImpactForceMode = r.ReadByte();
            d.ImpactDirection = r.ReadVector3();
            d.VapPreMass = r.ReadSingle();
            d.VapPreMassPercent = r.ReadSingle();
            d.VapPostVolume = r.ReadSingle();
            d.VapPostMass = r.ReadSingle();
            return d;
        }
    }
}
