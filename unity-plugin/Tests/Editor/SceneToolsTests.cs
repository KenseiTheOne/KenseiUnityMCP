using System;
using System.Linq;
using Kensei.UnityMcp.Tools;
using Kensei.UnityMcp.Tools.BuiltIn;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace Kensei.UnityMcp.Tests
{
    /// <summary>
    /// M3: target parsing and resolution, SerializedProperty writes of every kind, validation without partial writes.
    /// Test objects are created in the active scene without Undo (that does not mark it modified); everything the tools
    /// change goes through Undo and is reverted in TearDown, so the user's scene ends up exactly as clean as it was.
    /// (Unity refuses an additive scene next to an unsaved Untitled one, so a separate scene is not an option.)
    /// </summary>
    public class SceneToolsTests
    {
        int _undoGroup;
        M3TestAsset _asset;
        Material _material;
        GameObject _root;
        GameObject _probe;

        [SetUp]
        public void SetUp()
        {
            Undo.IncrementCurrentGroup();
            _undoGroup = Undo.GetCurrentGroup();
            _root = new GameObject("M3Root");
            Child(_root, "Twin");
            Child(_root, "Twin");
            var unique = Child(_root, "Unique");
            unique.AddComponent<BoxCollider>();
            unique.AddComponent<BoxCollider>();
            Child(unique, "Leaf");
            _probe = new GameObject("M3Probe");

            _asset = ScriptableObject.CreateInstance<M3TestAsset>();
            _material = new Material(Shader.Find("Hidden/InternalErrorShader")) { name = "M3TestMaterial" };
        }

        [TearDown]
        public void TearDown()
        {
            Undo.RevertAllDownToGroup(_undoGroup);
            foreach (var obj in new Object[] { _asset, _material, _root, _probe })
            {
                if (obj == null) continue;
                Undo.ClearUndo(obj);
                Object.DestroyImmediate(obj);
            }
        }

        static GameObject Child(GameObject parent, string name)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent.transform, false);
            return go;
        }

        // ------------------------------------------------------------------ parsing

        [Test]
        public void ParsesIdsAssetPathsAndHierarchyPaths()
        {
            bool IsScene(string n) => n == "Main";
            Assert.That(Targets.Parse(123, IsScene).Kind, Is.EqualTo(TargetKind.InstanceId));
            Assert.That(Targets.Parse(-21074, IsScene).Id, Is.EqualTo(-21074));
            Assert.That(Targets.Parse("-21074", IsScene).Id, Is.EqualTo(-21074));
            Assert.That(Targets.Parse(" 42 ", IsScene).Id, Is.EqualTo(42));

            var asset = Targets.Parse("Assets/Data/Config.asset", IsScene);
            Assert.That((asset.Kind, asset.Path), Is.EqualTo((TargetKind.AssetPath, "Assets/Data/Config.asset")));
            Assert.That(Targets.Parse("Packages/com.x/y.prefab", IsScene).Kind, Is.EqualTo(TargetKind.AssetPath));

            var path = Targets.Parse("/Root/Child/Leaf/", IsScene);
            Assert.That((path.Kind, path.Path, path.Scene), Is.EqualTo((TargetKind.Hierarchy, "Root/Child/Leaf", (string)null)));
            var scoped = Targets.Parse("Main:Root/Child", IsScene);
            Assert.That((scoped.Path, scoped.Scene), Is.EqualTo(("Root/Child", "Main")));
            var colon = Targets.Parse("Weapon:Sword/Tip", IsScene);
            Assert.That((colon.Path, colon.Scene), Is.EqualTo(("Weapon:Sword/Tip", (string)null)), "a prefix that is not a loaded scene is part of the name");
            Assert.That(Targets.Parse("AssetsFolder/Child", IsScene).Kind, Is.EqualTo(TargetKind.Hierarchy));
            Assert.That(Targets.Parse("12345678901", IsScene).Kind, Is.EqualTo(TargetKind.Hierarchy), "too long for an instance id");

            foreach (var bad in new JToken[] { "", "  ", "A//B", "Main:", true, 1.5, new JObject(), 99999999999L, JValue.CreateNull() })
                Assert.Throws<InvalidParamsException>(() => Targets.Parse(bad, IsScene), bad.ToString());
        }

        [Test]
        public void ParsesComponentSpecs()
        {
            Assert.That(Targets.ParseComponentSpec("BoxCollider"), Is.EqualTo(("BoxCollider", 0)));
            Assert.That(Targets.ParseComponentSpec(" BoxCollider#1 "), Is.EqualTo(("BoxCollider", 1)));
            Assert.That(Targets.ParseComponentSpec("UnityEngine.BoxCollider#2"), Is.EqualTo(("UnityEngine.BoxCollider", 2)));
            foreach (var bad in new[] { "", "#1", "Box#x", "Box#-1" })
                Assert.Throws<InvalidParamsException>(() => Targets.ParseComponentSpec(bad), bad);
        }

        [Test]
        public void ConvertsFriendlyPropertyPaths()
        {
            Assert.That(PropertyValues.ToPropertyPath("items[2].x"), Is.EqualTo("items.Array.data[2].x"));
            Assert.That(PropertyValues.ToPropertyPath("a[0][1]"), Is.EqualTo("a.Array.data[0].Array.data[1]"));
            Assert.That(PropertyValues.ToPropertyPath("items.Array.data[2]"), Is.EqualTo("items.Array.data[2]"));
            Assert.That(PropertyValues.ToFriendlyPath("items.Array.data[2].x"), Is.EqualTo("items[2].x"));
        }

        [Test]
        public void LevenshteinIsCapped()
        {
            Assert.That(Targets.Distance("player", "player", 2), Is.EqualTo(0));
            Assert.That(Targets.Distance("player", "playr", 2), Is.EqualTo(1));
            Assert.That(Targets.Distance("player", "enemy", 2), Is.EqualTo(3));
            Assert.That(Targets.Distance("a", "abcdefgh", 2), Is.EqualTo(3));
        }

        // ------------------------------------------------------------------ resolution

        [Test]
        public void ResolvesHierarchyPathsIdsScenePrefixesAndAssets()
        {
            var unique = _root.transform.Find("Unique").gameObject;
            Assert.That(Targets.Resolve("M3Root/Unique"), Is.SameAs(unique));
            Assert.That(Targets.Resolve("M3Root/Unique/Leaf"), Is.SameAs(unique.transform.GetChild(0).gameObject));
            Assert.That(Targets.Resolve(unique.GetInstanceID()), Is.SameAs(unique));
            Assert.That(Targets.Resolve(unique.GetInstanceID().ToString()), Is.SameAs(unique));
            Assert.That(Targets.Resolve($"{Targets.SceneLabel(unique.scene)}:M3Root/Unique"), Is.SameAs(unique));
            var several = SceneManager.loadedSceneCount > 1;
            Assert.That(Targets.DisplayPath(unique), Is.EqualTo(several ? $"{Targets.SceneLabel(unique.scene)}:M3Root/Unique" : "M3Root/Unique"),
                "the scene prefix appears only when several scenes are loaded");
            Assert.That(Targets.Resolve(Targets.DisplayPath(unique)), Is.SameAs(unique), "display paths resolve back");
            Assert.That(Targets.Resolve("Packages/com.kensei.unitymcp/package.json"), Is.Not.Null);
        }

        [Test]
        public void AmbiguousAndMissingTargetsExplainThemselves()
        {
            var twins = Enumerable.Range(0, _root.transform.childCount).Select(i => _root.transform.GetChild(i)).Where(t => t.name == "Twin").ToList();
            var ambiguous = Assert.Throws<ToolException>(() => Targets.Resolve("M3Root/Twin"));
            foreach (var twin in twins) StringAssert.Contains($"#{twin.gameObject.GetInstanceID()}", ambiguous.Message);

            var missing = Assert.Throws<ToolException>(() => Targets.Resolve("M3Root/Uniqeu"));
            StringAssert.Contains("has children: Twin, Twin, Unique", missing.Message);
            StringAssert.Contains("Similar:", missing.Message);
            StringAssert.Contains("M3Root/Unique", missing.Message);

            Assert.Throws<ToolException>(() => Targets.Resolve(int.MaxValue));
            var asset = Assert.Throws<ToolException>(() => Targets.Resolve("Assets/KenseiNoSuchFolder/x.mat"));
            StringAssert.Contains("No asset at", asset.Message);
        }

        [Test]
        public void FindsComponentsByNameIndexAndBaseType()
        {
            var unique = _root.transform.Find("Unique").gameObject;
            var colliders = unique.GetComponents<BoxCollider>();
            Assert.That(Targets.FindComponent(unique, "BoxCollider"), Is.SameAs(colliders[0]));
            Assert.That(Targets.FindComponent(unique, "BoxCollider#1"), Is.SameAs(colliders[1]));
            Assert.That(Targets.FindComponent(unique, "UnityEngine.BoxCollider#1"), Is.SameAs(colliders[1]));
            Assert.That(Targets.FindComponent(unique, "boxcollider"), Is.SameAs(colliders[0]));
            Assert.That(Targets.FindComponent(unique, "Collider#1"), Is.SameAs(colliders[1]), "base type");
            Assert.That(Targets.FindComponent(unique, "GameObject"), Is.SameAs(unique));
            Assert.Throws<ToolException>(() => Targets.FindComponent(unique, "BoxCollider#2"));
            StringAssert.Contains("matches 2 components",
                Assert.Throws<ToolException>(() => Targets.FindComponent(unique, "Collider")).Message, "a base type without #n is ambiguous");
            Assert.That(Targets.FindComponents(unique, "Collider"), Is.EqualTo(colliders), "reading: every match");
            Assert.That(Targets.FindComponents(unique, "BoxCollider"), Is.EqualTo(colliders));
            Assert.That(Targets.FindComponents(unique, "Collider#1"), Is.EqualTo(new[] { colliders[1] }));
            StringAssert.Contains("Components: Transform, BoxCollider, BoxCollider#1",
                Assert.Throws<ToolException>(() => Targets.FindComponent(unique, "Rigidbody")).Message);

            Assert.That(Targets.FindComponentType("Rigidbody"), Is.EqualTo(typeof(Rigidbody)));
            Assert.That(Targets.FindComponentType("UnityEngine.BoxCollider"), Is.EqualTo(typeof(BoxCollider)));
            StringAssert.Contains("Similar", Assert.Throws<ToolException>(() => Targets.FindComponentType("Rigidbdy")).Message);
        }

        // ------------------------------------------------------------------ writing every property kind

        static void Set(SerializedObject so, string path, JToken value)
        {
            var p = PropertyValues.Find(so, path);
            Assert.That(p, Is.Not.Null, path);
            PropertyValues.Write(p, value);
        }

        [Test]
        public void WritesEveryPropertyKind()
        {
            var probe = _probe;
            using (var so = new SerializedObject(_asset))
            {
                Set(so, "i", -7);
                Set(so, "l", 9007199254740993L);
                Set(so, "u", 4000000000L);
                Set(so, "ul", JToken.Parse("18446744073709551615"));
                Set(so, "s", -300);
                Set(so, "b", 255);
                Set(so, "f", 0.25);
                Set(so, "d", 1e-9);
                Set(so, "flag", true);
                Set(so, "text", "héllo");
                Set(so, "ch", "z");
                Set(so, "mode", "fast");
                Set(so, "v2", new JArray(1, 2));
                Set(so, "v3", JObject.Parse("{\"y\": 5}"));
                Set(so, "v4", JObject.Parse("{\"x\":1,\"y\":2,\"z\":3,\"w\":4}"));
                Set(so, "v2i", JObject.Parse("{\"x\":-1,\"y\":2}"));
                Set(so, "v3i", JObject.Parse("{\"z\":7}"));
                Set(so, "rect", JObject.Parse("{\"x\":1,\"y\":2,\"width\":3,\"height\":4}"));
                Set(so, "rectInt", JObject.Parse("{\"width\":8,\"height\":9}"));
                Set(so, "bounds", JObject.Parse("{\"center\":{\"x\":1},\"size\":{\"x\":2,\"y\":2,\"z\":2}}"));
                Set(so, "boundsInt", JObject.Parse("{\"position\":{\"x\":1,\"y\":1,\"z\":1},\"size\":{\"x\":3,\"y\":3,\"z\":3}}"));
                Set(so, "rot", JObject.Parse("{\"euler\":{\"y\":90}}"));
                Set(so, "color", "#FF000080");
                Set(so, "mask", "Default|Water");
                Set(so, "curve", JObject.Parse("{\"keys\":[{\"time\":0,\"value\":1},{\"time\":2,\"value\":3}]}"));
                Set(so, "gradient", JObject.Parse("{\"colorKeys\":[{\"time\":0,\"color\":{\"r\":1,\"g\":0,\"b\":0,\"a\":1}},{\"time\":1,\"color\":\"#0000FF\"}]}"));
                Set(so, "hash", "0123456789abcdef0123456789abcdef");
                Set(so, "material", _material.GetInstanceID());
                Set(so, "tr", probe.GetInstanceID());
                Set(so, "go", new JObject { ["ref"] = probe.GetInstanceID(), ["type"] = "GameObject" });
                Set(so, "numbers", new JArray(3, 1, 2));
                Set(so, "pairs", JArray.Parse("[{\"id\":1,\"label\":\"a\"},{\"id\":2,\"label\":\"b\"}]"));
                Set(so, "pairs[1].label", "B");
                Set(so, "pair", JObject.Parse("{\"id\":5}"));
                Set(so, "node", JObject.Parse("{\"weight\":0.5}"));
                Set(so, "hidden", 42);
                so.ApplyModifiedPropertiesWithoutUndo();
            }

            var a = _asset;
            Assert.That((a.i, a.l, a.u, a.ul, a.s, a.b), Is.EqualTo((-7, 9007199254740993L, 4000000000u, ulong.MaxValue, (short)-300, (byte)255)));
            Assert.That((a.f, a.d, a.flag, a.text, a.ch, a.mode), Is.EqualTo((0.25f, 1e-9, true, "héllo", 'z', M3Mode.Fast)));
            Assert.That((a.v2, a.v3, a.v4), Is.EqualTo((new Vector2(1, 2), new Vector3(0, 5, 0), new Vector4(1, 2, 3, 4))));
            Assert.That((a.v2i, a.v3i), Is.EqualTo((new Vector2Int(-1, 2), new Vector3Int(0, 0, 7))));
            Assert.That((a.rect, a.rectInt), Is.EqualTo((new Rect(1, 2, 3, 4), new RectInt(0, 0, 8, 9))));
            Assert.That(a.bounds, Is.EqualTo(new Bounds(new Vector3(1, 0, 0), new Vector3(2, 2, 2))));
            Assert.That(a.boundsInt, Is.EqualTo(new BoundsInt(Vector3Int.one, new Vector3Int(3, 3, 3))));
            Assert.That(Quaternion.Angle(a.rot, Quaternion.Euler(0, 90, 0)), Is.LessThan(0.01f));
            Assert.That(a.color, Is.EqualTo(new Color(1, 0, 0, 128 / 255f)));
            Assert.That(a.mask.value, Is.EqualTo((1 << 0) | (1 << 4)));
            Assert.That(a.curve.keys.Select(k => (k.time, k.value)), Is.EqualTo(new[] { (0f, 1f), (2f, 3f) }));
            Assert.That(a.gradient.colorKeys.Length, Is.EqualTo(2));
            Assert.That(a.gradient.Evaluate(1), Is.EqualTo(Color.blue));
            Assert.That(a.hash, Is.EqualTo(Hash128.Parse("0123456789abcdef0123456789abcdef")));
            Assert.That((a.material, a.tr, a.go), Is.EqualTo((_material, probe.transform, probe)));
            Assert.That(a.numbers, Is.EqualTo(new[] { 3, 1, 2 }));
            Assert.That(a.pairs.Select(p => (p.id, p.label)), Is.EqualTo(new[] { (1, "a"), (2, "B") }));
            Assert.That(a.pair.id, Is.EqualTo(5));
            Assert.That(a.node.weight, Is.EqualTo(0.5f));
            Assert.That(a.Hidden, Is.EqualTo(42), "private [SerializeField]");
        }

        [Test]
        public void WritesFlagsStaticFlagsNamedColorsAndQuaternions()
        {
            using (var so = new SerializedObject(_asset))
            {
                Set(so, "abilities", "Jump|Fly");
                so.ApplyModifiedPropertiesWithoutUndo();
                Assert.That(_asset.abilities, Is.EqualTo(M3Abilities.Jump | M3Abilities.Fly));
                Set(so, "abilities", new JArray("dash"));
                Set(so, "mode", 10);
                Set(so, "color", "red");
                Set(so, "rot", JObject.Parse("{\"x\":0,\"y\":0.7071068,\"z\":0,\"w\":0.7071068}"));
                Set(so, "text", new string('y', PropertyValues.MaxStringChars) + "… (12 chars)"); // not a marker: the count is too small
                so.ApplyModifiedPropertiesWithoutUndo();
            }
            Assert.That((_asset.abilities, _asset.mode, _asset.color), Is.EqualTo((M3Abilities.Dash, M3Mode.Fast, Color.red)));
            Assert.That(Quaternion.Angle(_asset.rot, Quaternion.Euler(0, 90, 0)), Is.LessThan(0.01f));

            _asset.abilities = M3Abilities.Jump | M3Abilities.Dash;
            using (var so = new SerializedObject(_asset))
            {
                var budget = new PropertyValues.ReadBudget(2, 5);
                Assert.That(Json.Serialize(PropertyValues.Read(so.FindProperty("abilities"), budget)), Is.EqualTo("\"Jump|Dash\""));
                Assert.That(Json.Serialize(PropertyValues.Read(so.FindProperty("rot"), budget)), Is.EqualTo("{\"euler\":{\"x\":0,\"y\":90,\"z\":0}}"));
            }

            using (var so = new SerializedObject(_probe))
            {
                Set(so, "m_StaticEditorFlags", "BatchingStatic|OccluderStatic");
                so.ApplyModifiedPropertiesWithoutUndo();
                Assert.That(GameObjectUtility.GetStaticEditorFlags(_probe), Is.EqualTo(StaticEditorFlags.BatchingStatic | StaticEditorFlags.OccluderStatic));
                so.Update();
                var read = Json.Serialize(PropertyValues.Read(so.FindProperty("m_StaticEditorFlags"), new PropertyValues.ReadBudget(2, 5)));
                Assert.That(read, Does.Contain("BatchingStatic").And.Contain("OccluderStatic").And.Contain("|"));
                Assert.Throws<PropertyValueException>(() => Set(so, "m_StaticEditorFlags", "NoSuchStatic"));
            }
        }

        [Test]
        public void ReadsValuesBackAsCompactJson()
        {
            _asset.v3 = new Vector3(0.1f, 2, -3);
            _asset.mode = M3Mode.Slow;
            _asset.numbers = Enumerable.Range(0, 30).ToArray();
            _asset.material = _material;
            _asset.mask = 1 << 4;
            using var so = new SerializedObject(_asset);
            var budget = new PropertyValues.ReadBudget(2, 5);
            string Read(string path) => Json.Serialize(PropertyValues.Read(PropertyValues.Find(so, path), budget));

            Assert.That(Read("v3"), Is.EqualTo("{\"x\":0.1,\"y\":2,\"z\":-3}"));
            Assert.That(Read("mode"), Is.EqualTo("\"Slow\""));
            Assert.That(Read("numbers"), Is.EqualTo("[0,1,2,3,4,\"… 25 more\"]"));
            Assert.That(Read("mask"), Is.EqualTo("[\"Water\"]"));
            Assert.That(Read("rot"), Does.Contain("\"euler\":{\"x\":0,\"y\":0,\"z\":0}"));
            StringAssert.Contains($"\"ref\":{_material.GetInstanceID()}", Read("material"));
            Assert.That(Read("hidden"), Is.EqualTo("1"));
            Assert.That(Read("node"), Is.EqualTo("{\"$type\":\"Kensei.UnityMcp.Tests.M3Node\",\"weight\":0}"));
        }

        [Test]
        public void RejectsValuesThatDoNotFit()
        {
            using var so = new SerializedObject(_asset);
            void Bad(string path, JToken value, string expected)
            {
                var e = Assert.Throws<PropertyValueException>(() => Set(so, path, value), $"{path} = {value}");
                StringAssert.Contains(expected, e.Message, path);
                StringAssert.StartsWith(PropertyValues.ToFriendlyPath(PropertyValues.Find(so, path).propertyPath), e.Message);
            }

            Bad("i", "x", "expected an integer");
            Bad("i", 1.5, "is not an integer");
            Bad("b", 256, "out of range");
            Bad("u", -1, "out of range");
            Bad("flag", 1, "true or false");
            Bad("text", 5, "a string");
            Bad("mode", "Medium", "expected one of Off=0, Slow=1, Fast=10");
            Bad("mode", 3, "3 is not a value of this enum");
            Bad("abilities", 8, "bits that are not flags of M3Abilities (None=0, Jump=1, Dash=2, Fly=4)");
            Bad("abilities", "Jump|Swim", "unknown flag 'Swim'");
            Bad("f", 1e40, "out of range for a float");
            Bad("v3", JObject.Parse("{\"x\":1e40}"), "out of range for a float");
            Bad("rot", JObject.Parse("{\"x\":0,\"y\":90,\"z\":0}"), "needs all of x,y,z,w");
            Bad("rot", JObject.Parse("{\"x\":0,\"y\":90,\"z\":0,\"w\":1}"), "within -1…1");
            Bad("rot", JObject.Parse("{\"euler\":{\"y\":90},\"x\":0,\"y\":0,\"z\":0,\"w\":1}"), "differ by 90");
            Bad("gradient", JObject.Parse("{\"colorKeys\":[1]}"), "colorKeys[0] must be an object");
            Bad("gradient", JObject.Parse("{\"colorKeys\":[{\"color\":\"red\"}],\"alphaKeys\":[{\"time\":{},\"alpha\":1}]}"), "alphaKeys[0].time");
            Bad("gradient", JObject.Parse("{\"colorKeys\":[{\"color\":\"red\"}],\"mode\":\"Sideways\"}"), "'mode' must be one of Blend");
            Bad("curve", JObject.Parse("{\"keys\":[{\"time\":\"a\",\"value\":1}]}"), "'keys[0].time' must be a number");
            Bad("curve", JObject.Parse("{\"keys\":[],\"postWrapMode\":\"Sideways\"}"), "'postWrapMode' must be one of");
            Bad("numbers", JArray.Parse("[1,2,\"… 3 more\"]"), "get_object prints for content it did not show");
            Bad("words", JArray.Parse("[\"a\",\"… 3 more\"]"), "get_object prints");
            Bad("pair", "{…}", "get_object prints");
            Bad("pairs", "[4 items]", "get_object prints");
            Bad("text", new string('y', PropertyValues.MaxStringChars) + "… (3000 chars)", "shortened text");
            Bad("v3", JObject.Parse("{\"q\":1}"), "unknown member 'q'");
            Bad("v3", new JArray(1, 2), "expected 3 numbers");
            Bad("rot", JObject.Parse("{\"x\":0,\"y\":0,\"z\":0,\"w\":0}"), "must not be zero");
            Bad("color", "notacolor", "is not a color");
            Bad("mask", "NoSuchLayer", "unknown layer");
            Bad("material", "M3Root/Unique", "the field holds a Material");
            Bad("material", "Nowhere/Nothing", "No object");
            Bad("numbers", "x", "a JSON array");
            Bad("pair", JObject.Parse("{\"nope\":1}"), "no field 'nope'");
        }

        // ------------------------------------------------------------------ modify_object through the registry

        static (bool isError, string text) Call(string tool, JObject arguments)
        {
            var registry = ToolRegistry.Discover(_ => { });
            Assert.That(registry.TryGet(tool, out var descriptor), Is.True, tool);
            try
            {
                var result = descriptor.Invoke(descriptor.BindArguments(arguments, null)).GetAwaiter().GetResult().ToJson();
                return (result["isError"]?.Value<bool>() == true, string.Join("\n", result["content"].Select(c => (string)c["text"])));
            }
            catch (ToolException e)
            {
                return (true, e.Message);
            }
        }

        [Test]
        public void ModifyValidatesEverythingBeforeWriting()
        {
            var id = _asset.GetInstanceID();
            var (isError, text) = Call("modify_object", JObject.FromObject(new
            {
                target = id,
                changes = new object[]
                {
                    new { property = "i", value = 5 },
                    new { property = "hidden", value = 9 },
                    new { property = "nope", value = 1 },
                    new { property = "mode", value = "Medium" },
                },
            }));
            Assert.That(isError, Is.True, text);
            StringAssert.Contains("Nothing was changed (2 of 4", text);
            StringAssert.Contains("changes[2]", text);
            StringAssert.Contains("changes[3]: mode:", text);
            Assert.That((_asset.i, _asset.Hidden, _asset.mode), Is.EqualTo((0, 1, M3Mode.Off)), "no partial write");

            (isError, text) = Call("modify_object", JObject.FromObject(new
            {
                target = id.ToString(),
                changes = new object[] { new { property = "i", value = 5 }, new { property = "hidden", value = 9 }, new { property = "numbers", value = new { size = 2 } } },
            }));
            Assert.That(isError, Is.False, text);
            Assert.That((_asset.i, _asset.Hidden, _asset.numbers.Length), Is.EqualTo((5, 9, 2)));
            StringAssert.Contains("M3TestAsset.hidden: 9", text);
        }

        [Test]
        public void ModifyFindsTheComponentAndChecksGameObjectFields()
        {
            var unique = _root.transform.Find("Unique").gameObject;
            var (isError, text) = Call("modify_object", JObject.FromObject(new
            {
                target = "M3Root/Unique",
                changes = new object[]
                {
                    new { property = "localPosition", value = new { x = 1, y = 2, z = 3 } },
                    new { component = "GameObject", property = "m_Layer", value = "Water" },
                    new { property = "m_Name", value = "Renamed" },
                    new { component = "BoxCollider#1", property = "m_Size", value = new { x = 4 } },
                    new { component = "BoxCollider#1", property = "m_IsTrigger", value = true },
                },
            }));
            Assert.That(isError, Is.False, text);
            Assert.That(unique.transform.localPosition, Is.EqualTo(new Vector3(1, 2, 3)));
            Assert.That((unique.layer, unique.name), Is.EqualTo((4, "Renamed")));
            var second = unique.GetComponents<BoxCollider>()[1];
            Assert.That((second.size.x, second.isTrigger), Is.EqualTo((4f, true)));
            Assert.That(unique.GetComponents<BoxCollider>()[0].isTrigger, Is.False);

            (isError, text) = Call("modify_object", JObject.FromObject(new
            {
                target = unique.GetInstanceID(),
                changes = new object[]
                {
                    new { property = "m_Center", value = new { x = 1 } },
                    new { property = "m_TagString", value = "NoSuchTag" },
                },
            }));
            Assert.That(isError, Is.True, text);
            StringAssert.Contains("several components (BoxCollider, BoxCollider#1)", text);
            StringAssert.Contains("tag 'NoSuchTag' is not defined", text);
        }

        [Test]
        public void ModifyRefusesBookkeepingFieldsAndExplainsMissingPaths()
        {
            var unique = _root.transform.Find("Unique").gameObject;
            var (isError, text) = Call("modify_object", JObject.FromObject(new
            {
                target = "M3Root/Unique",
                changes = new object[]
                {
                    new { component = "BoxCollider", property = "m_ObjectHideFlags", value = 61 },
                    new { component = "GameObject", property = "m_Component", value = new { size = 0 } },
                    new { component = "BoxCollider#1", property = "m_GameObject", value = "M3Probe" },
                    new { component = "Transform", property = "m_Father", value = JValue.CreateNull() },
                },
            }));
            Assert.That(isError, Is.True, text);
            StringAssert.Contains("Nothing was changed (4 of 4", text);
            StringAssert.Contains("BoxCollider.m_ObjectHideFlags is Unity's own bookkeeping", text);
            StringAssert.Contains("GameObject has no 'm_Component'", text);
            Assert.That(unique.GetComponents<BoxCollider>().All(c => c.hideFlags == HideFlags.None), Is.True);

            (isError, text) = Call("modify_object", JObject.FromObject(new
            {
                target = _asset.GetInstanceID(),
                changes = new object[] { new { property = "numbers[10]", value = 1 }, new { property = "pair.nope", value = 1 } },
            }));
            Assert.That(isError, Is.True, text);
            StringAssert.Contains("index 10 is past the end of 'numbers' (0 element(s))", text);
            StringAssert.Contains("'pair' has no field 'nope'; fields: id, label", text);

            (isError, text) = Call("remove_component", JObject.FromObject(new { target = "M3Root/Unique", component = "Collider" }));
            Assert.That(isError, Is.True, text);
            StringAssert.Contains("BoxCollider, BoxCollider#1", text);
            Assert.That(unique.GetComponents<BoxCollider>().Length, Is.EqualTo(2));
        }

        [Test]
        public void ModifyIsOneUndoStepAndUndoingItLeavesTheSceneClean()
        {
            var scene = _root.scene;
            var wasDirty = scene.isDirty;
            var (isError, text) = Call("modify_object", JObject.FromObject(new
            {
                target = _root.GetInstanceID(),
                changes = new object[]
                {
                    new { property = "m_LocalPosition", value = new { x = 3 } },
                    new { property = "m_LocalScale", value = new { y = 2 } },
                    new { property = "m_Name", value = "M3RootRenamed" },
                },
            }));
            Assert.That(isError, Is.False, text);
            Assert.That(scene.isDirty, Is.True, "the change marks the scene modified");
            Assert.That(Undo.GetCurrentGroupName(), Is.EqualTo("MCP: modify_object"));

            Undo.PerformUndo();
            Assert.That((_root.transform.localPosition.x, _root.transform.localScale.y, _root.name), Is.EqualTo((0f, 1f, "M3Root")), "one undo reverts the whole call");
            Assert.That(scene.isDirty, Is.EqualTo(wasDirty), "undoing back restores the clean state");
        }

        [Test]
        public void SceneToolsAreRegisteredWithTheirSchemas()
        {
            var registry = ToolRegistry.Discover(_ => { });
            var expected = new[]
            {
                "get_hierarchy", "find_objects", "get_object", "modify_object", "create_object", "instantiate_prefab", "destroy_object",
                "set_parent", "add_component", "remove_component", "open_scene", "save_scene", "open_prefab", "close_prefab",
                "save_prefab", "save_assets", "find_assets", "get_selection", "set_selection",
            };
            foreach (var name in expected) Assert.That(registry.TryGet(name, out _), Is.True, name);
            var readOnly = new[] { "get_hierarchy", "find_objects", "get_object", "find_assets", "get_selection" };
            foreach (var name in expected)
            {
                registry.TryGet(name, out var tool);
                Assert.That(tool.ReadOnly, Is.EqualTo(readOnly.Contains(name)), name);
            }

            registry.TryGet("get_object", out var getObject);
            Assert.That(getObject.InputSchema["properties"]["target"]["type"].ToObject<string[]>(), Is.EqualTo(new[] { "string", "integer" }));
            registry.TryGet("set_parent", out var setParent);
            Assert.That(setParent.InputSchema["required"].ToObject<string[]>(), Is.EqualTo(new[] { "target", "parent" }));
            Assert.That(setParent.InputSchema["properties"]["parent"]["type"].ToObject<string[]>(), Is.EqualTo(new[] { "string", "integer", "null" }));
            registry.TryGet("set_selection", out var setSelection);
            Assert.That(setSelection.InputSchema["properties"]["targets"]["items"]["type"].ToObject<string[]>(), Is.EqualTo(new[] { "string", "integer" }));
            registry.TryGet("modify_object", out var modify);
            Assert.That((string)modify.InputSchema["properties"]["changes"]["items"]["type"], Is.EqualTo("object"));
            Assert.That(modify.InputSchema["properties"]["changes"]["items"]["required"].ToObject<string[]>(), Is.EqualTo(new[] { "property", "value" }));
            Assert.That(modify.InputSchema["properties"]["changes"]["description"], Is.Not.Null, "the description survives a custom schema");
            registry.TryGet("create_object", out var create);
            Assert.That(create.InputSchema["properties"]["position"]["properties"]["x"]["type"].ToString(), Is.EqualTo("number"));
            registry.TryGet("get_hierarchy", out var hierarchy);
            Assert.That(hierarchy.InputSchema["properties"]["showComponents"], Is.Not.Null);
        }

        [Test]
        public void JTokenParametersAcceptAnyJsonAndNull()
        {
            Assert.That(SchemaBuilder.ConvertArgument(5, typeof(JToken), "t").ToString(), Is.EqualTo("5"));
            Assert.That(SchemaBuilder.ConvertArgument("a", typeof(JToken), "t").ToString(), Is.EqualTo("a"));
            Assert.That(SchemaBuilder.ConvertArgument(JValue.CreateNull(), typeof(JToken), "t"), Is.Null);
            Assert.That(SchemaBuilder.ForType(typeof(JToken)).Count, Is.EqualTo(0), "no type: any JSON value");
            var array = (JToken[])SchemaBuilder.ConvertArgument(new JArray(1, "x"), typeof(JToken[]), "t");
            Assert.That(array.Select(t => t.ToString()), Is.EqualTo(new[] { "1", "x" }));
        }
    }
}
