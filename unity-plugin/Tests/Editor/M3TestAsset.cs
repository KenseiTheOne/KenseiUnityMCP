using System;
using System.Collections.Generic;
using UnityEngine;

namespace Kensei.UnityMcp.Tests
{
    public enum M3Mode
    {
        Off,
        Slow,
        Fast = 10,
    }

    [Flags]
    public enum M3Abilities
    {
        None = 0,
        Jump = 1,
        Dash = 2,
        Fly = 4,
    }

    [Serializable]
    public struct M3Pair
    {
        public int id;
        public string label;
    }

    [Serializable]
    public class M3Node
    {
        public float weight;
    }

    /// <summary>One field of every kind of serialized property, for the modify_object/get_object tests.</summary>
    public class M3TestAsset : ScriptableObject
    {
        public int i;
        public long l;
        public uint u;
        public ulong ul;
        public short s;
        public byte b;
        public float f;
        public double d;
        public bool flag;
        public string text = "";
        public char ch = 'a';
        public M3Mode mode;
        public M3Abilities abilities;
        public string[] words = new string[0];
        public Vector2 v2;
        public Vector3 v3;
        public Vector4 v4;
        public Vector2Int v2i;
        public Vector3Int v3i;
        public Rect rect;
        public RectInt rectInt;
        public Bounds bounds;
        public BoundsInt boundsInt;
        public Quaternion rot = Quaternion.identity;
        public Color color = Color.white;
        public LayerMask mask;
        public AnimationCurve curve = AnimationCurve.Linear(0, 0, 1, 1);
        public Gradient gradient = new Gradient();
        public Hash128 hash;
        public Material material;
        public Transform tr;
        public GameObject go;
        public int[] numbers = new int[0];
        public List<M3Pair> pairs = new List<M3Pair>();
        public M3Pair pair;
        [SerializeReference] public M3Node node = new M3Node();
        [SerializeField] int hidden = 1;

        public int Hidden => hidden;
    }
}
