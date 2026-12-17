using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    /// <summary>A value that does not fit a property; reported with the property path, nothing is applied.</summary>
    internal sealed class PropertyValueException : ToolException
    {
        public PropertyValueException(string message) : base(message) { }
    }

    /// <summary>
    /// Converts between <see cref="SerializedProperty"/> values and compact JSON. Reading
    /// is bounded by a nesting depth, an array cap and a shared value budget; writing only changes the in-memory
    /// <see cref="SerializedObject"/>, so the caller applies all changes or none.
    /// </summary>
    internal static class PropertyValues
    {
        public const int MaxStringChars = 500;
        public const int MaxArraySize = 100_000;

        /// <summary>What get_object prints in place of values past the shared value budget.</summary>
        public const string BudgetMarker = "… (output limit)";

        // Markers get_object prints for content it did not show. Written back they would silently cut arrays and
        // strings, so modify_object refuses them (see RejectMarker).
        static readonly Regex StructuralMarker = new Regex(@"^(… \d+ more( \(output limit\))?|\{…\}|\{[^\s{}]+ …\}|\[\d+ items\]|… \(output limit\))\z", RegexOptions.CultureInvariant);
        static readonly Regex ArrayTailMarker = new Regex(@"^… \d+ more( \(output limit\))?\z", RegexOptions.CultureInvariant);
        static readonly Regex CutStringMarker = new Regex(@"… \((\d+) chars\)\z", RegexOptions.CultureInvariant);

        // ------------------------------------------------------------------ paths

        static readonly Regex FriendlyIndex = new Regex(@"(?<!\.Array\.data)\[(\d+)\]", RegexOptions.CultureInvariant);

        /// <summary>"items[2].x" → "items.Array.data[2].x" (the canonical form passes through).</summary>
        public static string ToPropertyPath(string path) => FriendlyIndex.Replace(path.Trim(), ".Array.data[$1]");

        /// <summary>"items.Array.data[2].x" → "items[2].x".</summary>
        public static string ToFriendlyPath(string path) => path.Replace(".Array.data[", "[");

        /// <summary>
        /// The property at <paramref name="path"/> (friendly or canonical), also trying Unity's "m_" naming
        /// ("localPosition" → "m_LocalPosition") for every segment that does not resolve as written.
        /// </summary>
        public static SerializedProperty Find(SerializedObject so, string path)
        {
            var canonical = ToPropertyPath(path);
            var direct = so.FindProperty(canonical);
            if (direct != null) return direct;

            SerializedProperty current = null;
            foreach (var segment in SplitPath(canonical))
            {
                SerializedProperty next;
                if (current == null) next = so.FindProperty(segment) ?? so.FindProperty(UnityName(segment));
                else if (segment.StartsWith("Array.data[", StringComparison.Ordinal)) next = current.FindPropertyRelative(segment);
                else next = current.FindPropertyRelative(segment) ?? current.FindPropertyRelative(UnityName(segment));
                if (next == null) return null;
                current = next;
            }
            return current;
        }

        /// <summary>
        /// Why <paramref name="path"/> does not resolve below its first segment: an index past the end of an array, or
        /// a field a struct does not have. Null when the first segment itself is unknown (the caller lists properties).
        /// </summary>
        public static string ExplainMissing(SerializedObject so, string path)
        {
            SerializedProperty current = null;
            foreach (var segment in SplitPath(ToPropertyPath(path)))
            {
                SerializedProperty next;
                if (current == null)
                {
                    next = so.FindProperty(segment) ?? so.FindProperty(UnityName(segment));
                    if (next == null) return null;
                }
                else if (segment.StartsWith("Array.data[", StringComparison.Ordinal))
                {
                    var owner = ToFriendlyPath(current.propertyPath);
                    if (!current.isArray || current.propertyType == SerializedPropertyType.String) return $"'{owner}' is not an array";
                    next = current.FindPropertyRelative(segment);
                    if (next == null)
                        return $"index {segment.Substring(11).TrimEnd(']')} is past the end of '{owner}' ({current.arraySize} element(s)); " +
                               "resize it first with {\"size\": n} or set the whole array";
                }
                else
                {
                    next = current.FindPropertyRelative(segment) ?? current.FindPropertyRelative(UnityName(segment));
                    if (next == null)
                    {
                        var fields = ChildNames(so, current);
                        return $"'{ToFriendlyPath(current.propertyPath)}' has no field '{segment}'" +
                               (fields.Count > 0 ? $"; fields: {string.Join(", ", fields)}" : $" (it is a {current.propertyType} value)");
                    }
                }
                current = next;
            }
            return null;
        }

        /// <summary>Splits on dots but keeps "Array.data[n]" together.</summary>
        static IEnumerable<string> SplitPath(string path)
        {
            var parts = path.Split('.');
            for (var i = 0; i < parts.Length; i++)
            {
                if (parts[i] == "Array" && i + 1 < parts.Length && parts[i + 1].StartsWith("data[", StringComparison.Ordinal))
                {
                    yield return "Array." + parts[i + 1];
                    i++;
                }
                else
                {
                    yield return parts[i];
                }
            }
        }

        static string UnityName(string name) =>
            name.StartsWith("m_", StringComparison.Ordinal) || name.Length == 0 ? name : "m_" + char.ToUpperInvariant(name[0]) + name.Substring(1);

        /// <summary>Names of the visible direct children (or top-level properties when <paramref name="parent"/> is null).</summary>
        public static List<string> ChildNames(SerializedObject so, SerializedProperty parent, int max = 40)
        {
            var names = new List<string>();
            var it = parent == null ? so.GetIterator() : parent.Copy();
            var end = parent?.GetEndProperty();
            var enter = true;
            while (it.NextVisible(enter))
            {
                enter = false;
                if (end != null && SerializedProperty.EqualContents(it, end)) break;
                if (names.Count == max)
                {
                    names.Add("…");
                    break;
                }
                names.Add(it.name);
            }
            return names;
        }

        // ------------------------------------------------------------------ reading

        /// <summary>Shared limits for one read: struct/array nesting, array elements, total values.</summary>
        internal sealed class ReadBudget
        {
            public ReadBudget(int depth, int maxArray, int maxValues = 5000)
            {
                Depth = depth;
                MaxArray = maxArray;
                ValuesLeft = maxValues;
            }

            public int Depth { get; }
            public int MaxArray { get; }
            public int ValuesLeft { get; set; }
        }

        public static JToken Read(SerializedProperty p, ReadBudget budget) => Read(p, budget, budget.Depth);

        static JToken Read(SerializedProperty p, ReadBudget budget, int depth)
        {
            if (--budget.ValuesLeft < 0) return BudgetMarker;
            switch (p.propertyType)
            {
                case SerializedPropertyType.Integer:
                    return IsStaticFlags(p) ? StaticFlagsJson(p.uintValue) : ReadInteger(p);
                case SerializedPropertyType.Boolean: return p.boolValue;
                case SerializedPropertyType.Float:
                    return p.numericType == SerializedPropertyNumericType.Double ? Number(p.doubleValue) : Number(p.floatValue);
                case SerializedPropertyType.String: return Truncate(p.stringValue);
                case SerializedPropertyType.Character: return ((char)p.intValue).ToString();
                case SerializedPropertyType.Color: return Color(p.colorValue);
                case SerializedPropertyType.ObjectReference: return Targets.RefJson(p.objectReferenceValue, p.objectReferenceInstanceIDValue);
                case SerializedPropertyType.ExposedReference: return Targets.RefJson(p.exposedReferenceValue, 0);
                case SerializedPropertyType.LayerMask: return LayerMaskJson(p.intValue);
                case SerializedPropertyType.RenderingLayerMask: return p.uintValue;
                case SerializedPropertyType.Enum: return EnumJson(p);
                case SerializedPropertyType.Vector2: return Vector(p.vector2Value.x, p.vector2Value.y);
                case SerializedPropertyType.Vector3: return Vector(p.vector3Value.x, p.vector3Value.y, p.vector3Value.z);
                case SerializedPropertyType.Vector4: return Vector(p.vector4Value.x, p.vector4Value.y, p.vector4Value.z, p.vector4Value.w);
                case SerializedPropertyType.Vector2Int: return new JObject { ["x"] = p.vector2IntValue.x, ["y"] = p.vector2IntValue.y };
                case SerializedPropertyType.Vector3Int:
                    return new JObject { ["x"] = p.vector3IntValue.x, ["y"] = p.vector3IntValue.y, ["z"] = p.vector3IntValue.z };
                case SerializedPropertyType.Quaternion: return QuaternionJson(p.quaternionValue);
                case SerializedPropertyType.Rect:
                    var r = p.rectValue;
                    return new JObject { ["x"] = Number(r.x), ["y"] = Number(r.y), ["width"] = Number(r.width), ["height"] = Number(r.height) };
                case SerializedPropertyType.RectInt:
                    var ri = p.rectIntValue;
                    return new JObject { ["x"] = ri.x, ["y"] = ri.y, ["width"] = ri.width, ["height"] = ri.height };
                case SerializedPropertyType.Bounds:
                    var b = p.boundsValue;
                    return new JObject { ["center"] = Vector(b.center.x, b.center.y, b.center.z), ["size"] = Vector(b.size.x, b.size.y, b.size.z) };
                case SerializedPropertyType.BoundsInt:
                    var bi = p.boundsIntValue;
                    return new JObject
                    {
                        ["position"] = new JObject { ["x"] = bi.position.x, ["y"] = bi.position.y, ["z"] = bi.position.z },
                        ["size"] = new JObject { ["x"] = bi.size.x, ["y"] = bi.size.y, ["z"] = bi.size.z },
                    };
                case SerializedPropertyType.Hash128: return p.hash128Value.ToString();
                case SerializedPropertyType.AnimationCurve: return CurveJson(p.animationCurveValue, budget.MaxArray);
                case SerializedPropertyType.Gradient: return GradientJson(p.gradientValue);
                case SerializedPropertyType.ArraySize: return p.intValue;
                case SerializedPropertyType.FixedBufferSize: return p.fixedBufferSize;
                case SerializedPropertyType.ManagedReference:
                    if (string.IsNullOrEmpty(p.managedReferenceFullTypename)) return JValue.CreateNull();
                    return Children(p, budget, depth, ManagedTypeName(p));
                case SerializedPropertyType.EntityId: return p.intValue;
            }

            if (p.isArray) return ReadArray(p, budget, depth, p.arraySize, p.GetArrayElementAtIndex);
            if (p.isFixedBuffer) return ReadArray(p, budget, depth, p.fixedBufferSize, p.GetFixedBufferElementAtIndex);
            if (p.propertyType == SerializedPropertyType.Generic) return Children(p, budget, depth, null);
            return $"<{p.propertyType}>";
        }

        static JToken ReadArray(SerializedProperty p, ReadBudget budget, int depth, int size, Func<int, SerializedProperty> element)
        {
            if (depth <= 0) return size == 0 ? new JArray() : (JToken)$"[{size} items]";
            var array = new JArray();
            var shown = Math.Min(size, budget.MaxArray);
            for (var i = 0; i < shown; i++)
            {
                if (budget.ValuesLeft <= 0)
                {
                    array.Add($"… {size - i} more (output limit)");
                    return array;
                }
                array.Add(Read(element(i), budget, depth - 1));
            }
            if (size > shown) array.Add($"… {size - shown} more");
            return array;
        }

        static JToken Children(SerializedProperty p, ReadBudget budget, int depth, string managedType)
        {
            if (depth <= 0) return managedType != null ? (JToken)$"{{{managedType} …}}" : "{…}";
            var obj = new JObject();
            if (managedType != null) obj["$type"] = managedType;
            var it = p.Copy();
            var end = p.GetEndProperty();
            var enter = true;
            while (it.NextVisible(enter))
            {
                enter = false;
                if (SerializedProperty.EqualContents(it, end)) break;
                if (budget.ValuesLeft <= 0)
                {
                    obj["…"] = BudgetMarker;
                    break;
                }
                obj[it.name] = Read(it, budget, depth - 1);
            }
            return obj;
        }

        static JToken ReadInteger(SerializedProperty p)
        {
            switch (p.numericType)
            {
                case SerializedPropertyNumericType.UInt64: return p.ulongValue;
                case SerializedPropertyNumericType.Int64: return p.longValue;
                case SerializedPropertyNumericType.UInt32: return p.uintValue;
                default: return p.longValue;
            }
        }

        static JToken EnumJson(SerializedProperty p)
        {
            var type = EnumType(p);
            if (type != null && IsFlags(type)) return FlagsJson(type, p.intValue);
            var index = p.enumValueIndex;
            var names = p.enumNames;
            return index >= 0 && index < names.Length ? (JToken)names[index] : p.intValue;
        }

        /// <summary>A [Flags] value as "A|B" (the input form too), or the number when it has bits without a name.</summary>
        static JToken FlagsJson(Type type, long value)
        {
            var text = Enum.ToObject(type, value).ToString();
            if (text.Length > 0 && (char.IsDigit(text[0]) || text[0] == '-')) return value;
            return text.Replace(", ", "|");
        }

        static bool IsFlags(Type enumType) => enumType.IsDefined(typeof(FlagsAttribute), false);

        // ScriptAttributeUtility.GetFieldInfoFromProperty is internal (Unity 6.3); without it enums of scripts are
        // handled through the SerializedProperty alone (names, enumValueIndex), as for native enums.
        static readonly MethodInfo FieldInfoFromProperty = typeof(Editor).Assembly.GetType("UnityEditor.ScriptAttributeUtility")
            ?.GetMethod("GetFieldInfoFromProperty", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null,
                new[] { typeof(SerializedProperty), typeof(Type).MakeByRefType() }, null);

        /// <summary>The C# enum type of a script's enum field, or null (native property, or the lookup is unavailable).</summary>
        static Type EnumType(SerializedProperty p)
        {
            if (FieldInfoFromProperty == null) return null;
            try
            {
                var args = new object[] { p, null };
                FieldInfoFromProperty.Invoke(null, args);
                return args[1] is Type type && type.IsEnum ? type : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>"Slow=0, Fast=1, …" for error messages.</summary>
        static string EnumValues(Type type) =>
            string.Join(", ", Enum.GetNames(type).Select(n => $"{n}={Convert.ToInt64(Enum.Parse(type, n), CultureInfo.InvariantCulture)}"));

        static bool IsStaticFlags(SerializedProperty p) => p.propertyPath == "m_StaticEditorFlags" && p.serializedObject.targetObject is GameObject;

        static JToken StaticFlagsJson(uint flags)
        {
            if (flags == 0) return "Nothing";
            if (flags == uint.MaxValue) return "Everything";
            var text = ((StaticEditorFlags)flags).ToString();
            return char.IsDigit(text[0]) ? (JToken)flags : text.Replace(", ", "|");
        }

        static string ManagedTypeName(SerializedProperty p)
        {
            // "AssemblyName Namespace.Type"
            var full = p.managedReferenceFullTypename;
            var space = full.IndexOf(' ');
            return space >= 0 ? full.Substring(space + 1) : full;
        }

        static JToken LayerMaskJson(int mask)
        {
            if (mask == 0) return new JArray();
            if (mask == -1) return "Everything";
            var names = new JArray();
            for (var i = 0; i < 32; i++)
            {
                if ((mask & (1 << i)) == 0) continue;
                var name = LayerMask.LayerToName(i);
                if (string.IsNullOrEmpty(name)) return mask; // a bit without a layer name: the plain number says more
                names.Add(name);
            }
            return names;
        }

        /// <summary>
        /// Euler angles only: half the tokens of x,y,z,w plus euler, and nothing stale to copy back next to an edited
        /// angle. modify_object takes x,y,z,w too.
        /// </summary>
        static JObject QuaternionJson(Quaternion q)
        {
            var e = q.eulerAngles;
            return new JObject { ["euler"] = Vector(Round(e.x), Round(e.y), Round(e.z)) };
        }

        static float Round(float v) => (float)Math.Round(v, 3);

        static JToken CurveJson(AnimationCurve curve, int maxKeys)
        {
            if (curve == null) return JValue.CreateNull();
            var keys = new JArray();
            foreach (var k in curve.keys.Take(maxKeys))
                keys.Add(new JObject { ["time"] = Number(k.time), ["value"] = Number(k.value), ["inTangent"] = Number(k.inTangent), ["outTangent"] = Number(k.outTangent) });
            if (curve.length > maxKeys) keys.Add($"… {curve.length - maxKeys} more");
            return new JObject { ["keys"] = keys, ["preWrapMode"] = curve.preWrapMode.ToString(), ["postWrapMode"] = curve.postWrapMode.ToString() };
        }

        static JToken GradientJson(Gradient g)
        {
            if (g == null) return JValue.CreateNull();
            return new JObject
            {
                ["mode"] = g.mode.ToString(),
                ["colorKeys"] = new JArray(g.colorKeys.Select(k => new JObject { ["time"] = Number(k.time), ["color"] = Color(k.color) })),
                ["alphaKeys"] = new JArray(g.alphaKeys.Select(k => new JObject { ["time"] = Number(k.time), ["alpha"] = Number(k.alpha) })),
            };
        }

        static JObject Color(Color c) => new JObject { ["r"] = Number(c.r), ["g"] = Number(c.g), ["b"] = Number(c.b), ["a"] = Number(c.a) };

        public static JObject Vector(params float[] values)
        {
            var names = new[] { "x", "y", "z", "w" };
            var obj = new JObject();
            for (var i = 0; i < values.Length; i++) obj[names[i]] = Number(values[i]);
            return obj;
        }

        /// <summary>The shortest decimal that round-trips the float (0.1f prints as 0.1, not 0.100000001490116).</summary>
        public static JToken Number(float f) =>
            float.IsNaN(f) || float.IsInfinity(f)
                ? (JToken)f.ToString(CultureInfo.InvariantCulture)
                : Number(double.Parse(f.ToString("R", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture));

        /// <summary>Whole numbers without ".0" (fewer tokens, same JSON value).</summary>
        static JToken Number(double d)
        {
            if (double.IsNaN(d) || double.IsInfinity(d)) return d.ToString(CultureInfo.InvariantCulture);
            return Math.Abs(d) < 1e15 && d == Math.Floor(d) ? new JValue((long)d) : new JValue(d);
        }

        static string Truncate(string s) =>
            s == null || s.Length <= MaxStringChars ? s : s.Substring(0, MaxStringChars) + $"… ({s.Length} chars)";

        // ------------------------------------------------------------------ writing

        /// <summary>
        /// Sets <paramref name="value"/> on <paramref name="p"/> in its SerializedObject (not applied).
        /// </summary>
        /// <exception cref="PropertyValueException">The value does not fit; the message starts with the property path.</exception>
        public static void Write(SerializedProperty p, JToken value)
        {
            try
            {
                WriteValue(p, value ?? JValue.CreateNull());
            }
            catch (PropertyValueException)
            {
                throw;
            }
            catch (ToolException e)
            {
                throw Fail(p, e.Message);
            }
            catch (InvalidParamsException e)
            {
                throw Fail(p, e.Message);
            }
            catch (Exception e) when (e is FormatException || e is OverflowException || e is ArgumentException || e is InvalidCastException
                                      || e is InvalidOperationException)
            {
                // InvalidOperationException: JToken accessors on a value of an unexpected shape (e.g. key["time"] on a number).
                throw Fail(p, e.Message);
            }
        }

        /// <summary>Refuses get_object's markers for content it did not show (see <see cref="StructuralMarker"/>).</summary>
        static void RejectMarker(SerializedProperty p, string s)
        {
            if (p.propertyType == SerializedPropertyType.String)
            {
                var cut = CutStringMarker.Match(s);
                if (cut.Success && cut.Index == MaxStringChars && int.TryParse(cut.Groups[1].Value, out var length) && length > MaxStringChars)
                    throw Fail(p, $"this is get_object's shortened text (first {MaxStringChars} of {length} chars), not the whole string; " +
                                  "pass the complete text (read it in full with run_csharp if needed)");
                if (!ArrayTailMarker.IsMatch(s) && s != BudgetMarker) return;
            }
            else if (!StructuralMarker.IsMatch(s))
            {
                return;
            }
            throw Fail(p, $"\"{s}\" is what get_object prints for content it did not show, not a value; read it with a larger " +
                          "depth/maxArray, or change single elements or fields by path (\"items[3]\", \"pair.id\")");
        }

        static void WriteValue(SerializedProperty p, JToken v)
        {
            if (!p.editable) throw Fail(p, "the property is not editable");
            if (v.Type == JTokenType.String) RejectMarker(p, (string)v);
            switch (p.propertyType)
            {
                case SerializedPropertyType.Integer: WriteInteger(p, v); return;
                case SerializedPropertyType.Boolean:
                    if (v.Type != JTokenType.Boolean) throw Expect(p, "true or false", v);
                    p.boolValue = (bool)v;
                    return;
                case SerializedPropertyType.Float:
                    var d = ToDouble(p, v);
                    if (p.numericType == SerializedPropertyNumericType.Double) p.doubleValue = d;
                    else p.floatValue = ToFloat(p, d, null);
                    return;
                case SerializedPropertyType.String:
                    if (v.Type != JTokenType.String) throw Expect(p, "a string", v);
                    p.stringValue = (string)v;
                    return;
                case SerializedPropertyType.Character:
                    if (v.Type == JTokenType.String && ((string)v).Length == 1) p.intValue = ((string)v)[0];
                    else if (v.Type == JTokenType.Integer && (long)v >= 0 && (long)v <= char.MaxValue) p.intValue = (int)(long)v;
                    else throw Expect(p, "a one-character string", v);
                    return;
                case SerializedPropertyType.Color: p.colorValue = ToColor(p, v, p.colorValue); return;
                case SerializedPropertyType.ObjectReference: WriteReference(p, v); return;
                case SerializedPropertyType.LayerMask: p.intValue = ToLayerMask(p, v); return;
                case SerializedPropertyType.RenderingLayerMask: p.uintValue = (uint)ToInteger(p, v, 0, uint.MaxValue); return;
                case SerializedPropertyType.Enum: WriteEnum(p, v); return;
                case SerializedPropertyType.Vector2:
                    var v2 = Floats(p, v, new[] { "x", "y" }, new[] { p.vector2Value.x, p.vector2Value.y });
                    p.vector2Value = new Vector2(v2[0], v2[1]);
                    return;
                case SerializedPropertyType.Vector3: p.vector3Value = ToVector3(p, v, p.vector3Value); return;
                case SerializedPropertyType.Vector4:
                    var c4 = p.vector4Value;
                    var v4 = Floats(p, v, new[] { "x", "y", "z", "w" }, new[] { c4.x, c4.y, c4.z, c4.w });
                    p.vector4Value = new Vector4(v4[0], v4[1], v4[2], v4[3]);
                    return;
                case SerializedPropertyType.Vector2Int:
                    var i2 = Ints(p, v, new[] { "x", "y" }, new[] { p.vector2IntValue.x, p.vector2IntValue.y });
                    p.vector2IntValue = new Vector2Int(i2[0], i2[1]);
                    return;
                case SerializedPropertyType.Vector3Int:
                    var c3 = p.vector3IntValue;
                    var i3 = Ints(p, v, new[] { "x", "y", "z" }, new[] { c3.x, c3.y, c3.z });
                    p.vector3IntValue = new Vector3Int(i3[0], i3[1], i3[2]);
                    return;
                case SerializedPropertyType.Quaternion: p.quaternionValue = ToQuaternion(p, v, p.quaternionValue); return;
                case SerializedPropertyType.Rect:
                    var r = p.rectValue;
                    var rf = Floats(p, v, new[] { "x", "y", "width", "height" }, new[] { r.x, r.y, r.width, r.height });
                    p.rectValue = new Rect(rf[0], rf[1], rf[2], rf[3]);
                    return;
                case SerializedPropertyType.RectInt:
                    var ri = p.rectIntValue;
                    var rif = Ints(p, v, new[] { "x", "y", "width", "height" }, new[] { ri.x, ri.y, ri.width, ri.height });
                    p.rectIntValue = new RectInt(rif[0], rif[1], rif[2], rif[3]);
                    return;
                case SerializedPropertyType.Bounds: p.boundsValue = ToBounds(p, v, p.boundsValue); return;
                case SerializedPropertyType.BoundsInt: p.boundsIntValue = ToBoundsInt(p, v, p.boundsIntValue); return;
                case SerializedPropertyType.Hash128:
                    if (v.Type != JTokenType.String) throw Expect(p, "a 32-digit hex string", v);
                    var hash = Hash128.Parse((string)v);
                    if (!hash.isValid && ((string)v).Trim('0').Length > 0) throw Fail(p, $"'{v}' is not a Hash128 (32 hex digits)");
                    p.hash128Value = hash;
                    return;
                case SerializedPropertyType.AnimationCurve: p.animationCurveValue = ToCurve(p, v, p.animationCurveValue); return;
                case SerializedPropertyType.Gradient: p.gradientValue = ToGradient(p, v); return;
                case SerializedPropertyType.ArraySize: p.intValue = (int)ToInteger(p, v, 0, MaxArraySize); return;
                case SerializedPropertyType.ManagedReference: WriteManagedReference(p, v); return;
                case SerializedPropertyType.ExposedReference:
                case SerializedPropertyType.FixedBufferSize:
                case SerializedPropertyType.EntityId:
                    throw Fail(p, $"{p.propertyType} properties cannot be set by modify_object; use run_csharp");
            }

            if (p.isArray) { WriteArray(p, v); return; }
            if (p.isFixedBuffer) { WriteFixedBuffer(p, v); return; }
            if (p.propertyType == SerializedPropertyType.Generic) { WriteChildren(p, v); return; }
            throw Fail(p, $"{p.propertyType} properties are not supported; use run_csharp");
        }

        static void WriteInteger(SerializedProperty p, JToken v)
        {
            // StaticEditorFlags is serialized as a plain UInt32; names are accepted as get_object prints them.
            if (IsStaticFlags(p) && (v.Type == JTokenType.String && !uint.TryParse((string)v, out _) || v is JArray))
            {
                p.uintValue = v is JArray names ? ParseStaticFlags(p, string.Join("|", names.Select(StaticFlagName(p)))) : ParseStaticFlags(p, (string)v);
                return;
            }
            switch (p.numericType)
            {
                case SerializedPropertyNumericType.Int8: p.intValue = (int)ToInteger(p, v, sbyte.MinValue, sbyte.MaxValue); return;
                case SerializedPropertyNumericType.UInt8: p.intValue = (int)ToInteger(p, v, byte.MinValue, byte.MaxValue); return;
                case SerializedPropertyNumericType.Int16: p.intValue = (int)ToInteger(p, v, short.MinValue, short.MaxValue); return;
                case SerializedPropertyNumericType.UInt16: p.intValue = (int)ToInteger(p, v, ushort.MinValue, ushort.MaxValue); return;
                case SerializedPropertyNumericType.UInt32: p.uintValue = (uint)ToInteger(p, v, uint.MinValue, uint.MaxValue); return;
                case SerializedPropertyNumericType.Int64: p.longValue = (long)ToInteger(p, v, long.MinValue, long.MaxValue); return;
                case SerializedPropertyNumericType.UInt64: p.ulongValue = (ulong)ToInteger(p, v, ulong.MinValue, ulong.MaxValue); return;
                default:
                    p.intValue = (int)ToInteger(p, v, int.MinValue, int.MaxValue);
                    return;
            }
        }

        static Func<JToken, string> StaticFlagName(SerializedProperty p) =>
            t => t.Type == JTokenType.String ? (string)t : throw Fail(p, $"static flags are names, got {Show(t)}");

        static uint ParseStaticFlags(SerializedProperty p, string text)
        {
            if (text.Trim() == "Everything") return uint.MaxValue;
            if (text.Trim() == "Nothing") return 0;
            uint flags = 0;
            foreach (var part in text.Split('|', ',').Select(s => s.Trim()).Where(s => s.Length > 0))
            {
                if (!Enum.TryParse<StaticEditorFlags>(part, true, out var flag) || !Enum.IsDefined(typeof(StaticEditorFlags), flag))
                    throw Fail(p, $"unknown static flag '{part}'; known: {string.Join(", ", Enum.GetNames(typeof(StaticEditorFlags)))}");
                flags |= (uint)flag;
            }
            return flags;
        }

        static decimal ToInteger(SerializedProperty p, JToken v, decimal min, decimal max)
        {
            decimal value;
            if (v.Type == JTokenType.Integer || v.Type == JTokenType.Float)
                value = decimal.Parse(v.ToString(Newtonsoft.Json.Formatting.None), NumberStyles.Float, CultureInfo.InvariantCulture);
            else if (v.Type == JTokenType.String && decimal.TryParse((string)v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                value = parsed;
            else throw Expect(p, "an integer", v);
            if (value != decimal.Truncate(value)) throw Fail(p, $"{value.ToString(CultureInfo.InvariantCulture)} is not an integer");
            if (value < min || value > max)
            {
                var kind = p.numericType == SerializedPropertyNumericType.Unknown ? "" : $" for {p.numericType}";
                throw Fail(p, $"{value.ToString(CultureInfo.InvariantCulture)} is out of range{kind} ({min.ToString(CultureInfo.InvariantCulture)}…{max.ToString(CultureInfo.InvariantCulture)})");
            }
            return value;
        }

        static double ToDouble(SerializedProperty p, JToken v)
        {
            if (v.Type == JTokenType.Integer || v.Type == JTokenType.Float) return (double)v;
            if (v.Type == JTokenType.String)
            {
                var s = ((string)v).Trim();
                if (s == "NaN") return double.NaN;
                if (s == "Infinity") return double.PositiveInfinity;
                if (s == "-Infinity") return double.NegativeInfinity;
            }
            throw Expect(p, "a number", v);
        }

        /// <summary>A double as a float; a finite number beyond the float range is an error, not Infinity.</summary>
        static float ToFloat(SerializedProperty p, double d, string member)
        {
            var f = (float)d;
            if (float.IsInfinity(f) && !double.IsInfinity(d))
                throw Fail(p, $"{(member == null ? "" : $"'{member}': ")}{d.ToString(CultureInfo.InvariantCulture)} is out of range for a float (±3.4e38)");
            return f;
        }

        /// <summary>Members of a JSON object (missing ones keep <paramref name="current"/>) or a JSON array in order.</summary>
        static float[] Floats(SerializedProperty p, JToken v, string[] names, float[] current)
        {
            var result = (float[])current.Clone();
            foreach (var (index, token) in Members(p, v, names))
                result[index] = Number(p, token, names[index]);
            return result;
        }

        /// <summary>A JSON number as a float, or an error naming <paramref name="what"/>.</summary>
        static float Number(SerializedProperty p, JToken token, string what)
        {
            if (token.Type != JTokenType.Integer && token.Type != JTokenType.Float) throw Fail(p, $"'{what}' must be a number, got {Show(token)}");
            return ToFloat(p, (double)token, what);
        }

        static int[] Ints(SerializedProperty p, JToken v, string[] names, int[] current)
        {
            var result = (int[])current.Clone();
            foreach (var (index, token) in Members(p, v, names))
            {
                if (token.Type != JTokenType.Integer) throw Fail(p, $"'{names[index]}' must be an integer, got {Show(token)}");
                var n = (long)token;
                if (n < int.MinValue || n > int.MaxValue) throw Fail(p, $"'{names[index]}' is out of range");
                result[index] = (int)n;
            }
            return result;
        }

        static IEnumerable<(int index, JToken value)> Members(SerializedProperty p, JToken v, string[] names)
        {
            var shape = "{" + string.Join(",", names) + "}";
            if (v is JArray array)
            {
                if (array.Count != names.Length) throw Fail(p, $"expected {names.Length} numbers or an object {shape}, got {array.Count}");
                return array.Select((t, i) => (i, t)).ToList();
            }
            if (!(v is JObject obj)) throw Expect(p, $"an object {shape}", v);
            var result = new List<(int, JToken)>();
            foreach (var member in obj.Properties())
            {
                var index = Array.FindIndex(names, n => string.Equals(n, member.Name, StringComparison.OrdinalIgnoreCase));
                if (index < 0) throw Fail(p, $"unknown member '{member.Name}'; expected {shape}");
                result.Add((index, member.Value));
            }
            return result;
        }

        public static Vector3 ToVector3(SerializedProperty p, JToken v, Vector3 current)
        {
            var f = Floats(p, v, new[] { "x", "y", "z" }, new[] { current.x, current.y, current.z });
            return new Vector3(f[0], f[1], f[2]);
        }

        static Color ToColor(SerializedProperty p, JToken v, Color current)
        {
            if (v.Type == JTokenType.String)
            {
                // Named colors ("red") as they are, hex with or without '#'.
                var text = ((string)v).Trim();
                if (ColorUtility.TryParseHtmlString(text, out var parsed) || !text.StartsWith("#", StringComparison.Ordinal) && ColorUtility.TryParseHtmlString("#" + text, out parsed))
                    return parsed;
                throw Fail(p, $"'{v}' is not a color; pass {{r,g,b,a}} (0…1), \"#RRGGBB[AA]\" or a name such as \"red\"");
            }
            var c = Floats(p, v, new[] { "r", "g", "b", "a" }, new[] { current.r, current.g, current.b, current.a });
            return new Color(c[0], c[1], c[2], c[3]);
        }

        const string QuaternionHint = "for angles in degrees pass {\"euler\":{\"x\":0,\"y\":90,\"z\":0}}";

        /// <summary>
        /// {euler:{x,y,z}} (missing angles keep theirs) or all four of x,y,z,w. A partial {x,y,z} is refused: it is
        /// almost always meant as angles, and as a quaternion it would silently give a very different rotation.
        /// </summary>
        static Quaternion ToQuaternion(SerializedProperty p, JToken v, Quaternion current)
        {
            Quaternion? fromEuler = null;
            var components = v;
            if (v is JObject obj && obj.TryGetValue("euler", out var euler))
            {
                var e = Floats(p, euler, new[] { "x", "y", "z" }, new[] { current.eulerAngles.x, current.eulerAngles.y, current.eulerAngles.z });
                fromEuler = Quaternion.Euler(e[0], e[1], e[2]);
                var rest = new JObject(obj.Properties().Where(m => m.Name != "euler"));
                if (rest.Count == 0) return fromEuler.Value;
                components = rest;
            }
            if (components is JObject given)
            {
                var missing = new[] { "x", "y", "z", "w" }.Where(n => !given.Properties().Any(m => string.Equals(m.Name, n, StringComparison.OrdinalIgnoreCase))).ToList();
                if (missing.Count > 0)
                    throw Fail(p, $"a quaternion needs all of x,y,z,w (normalized; missing {string.Join(",", missing)}); {QuaternionHint}");
            }
            var q = Floats(p, components, new[] { "x", "y", "z", "w" }, new[] { current.x, current.y, current.z, current.w });
            if (q.Any(c => Math.Abs(c) > 1 + 1e-3))
                throw Fail(p, $"quaternion components are within -1…1 (got {string.Join(", ", q.Select(c => c.ToString(CultureInfo.InvariantCulture)))}); {QuaternionHint}");
            var result = new Quaternion(q[0], q[1], q[2], q[3]);
            var length = Math.Sqrt(q.Sum(x => (double)x * x));
            if (length < 1e-6) throw Fail(p, $"a quaternion must not be zero; {QuaternionHint}");
            if (Math.Abs(length - 1) > 1e-3) result = result.normalized;
            if (fromEuler.HasValue)
            {
                var angle = Quaternion.Angle(fromEuler.Value, result);
                if (angle > 0.05f) throw Fail(p, $"'euler' and x,y,z,w are both given and differ by {Round(angle)}°; pass only one of them");
            }
            return result;
        }

        static Bounds ToBounds(SerializedProperty p, JToken v, Bounds current)
        {
            if (!(v is JObject obj)) throw Expect(p, "an object {center:{x,y,z}, size:{x,y,z}} (or extents)", v);
            var bounds = current;
            foreach (var member in obj.Properties())
            {
                switch (member.Name)
                {
                    case "center": bounds.center = ToVector3(p, member.Value, bounds.center); break;
                    case "size": bounds.size = ToVector3(p, member.Value, bounds.size); break;
                    case "extents": bounds.extents = ToVector3(p, member.Value, bounds.extents); break;
                    default: throw Fail(p, $"unknown member '{member.Name}'; expected center, size or extents");
                }
            }
            return bounds;
        }

        static BoundsInt ToBoundsInt(SerializedProperty p, JToken v, BoundsInt current)
        {
            if (!(v is JObject obj)) throw Expect(p, "an object {position:{x,y,z}, size:{x,y,z}}", v);
            var position = current.position;
            var size = current.size;
            foreach (var member in obj.Properties())
            {
                var names = new[] { "x", "y", "z" };
                switch (member.Name)
                {
                    case "position":
                        var pi = Ints(p, member.Value, names, new[] { position.x, position.y, position.z });
                        position = new Vector3Int(pi[0], pi[1], pi[2]);
                        break;
                    case "size":
                        var si = Ints(p, member.Value, names, new[] { size.x, size.y, size.z });
                        size = new Vector3Int(si[0], si[1], si[2]);
                        break;
                    default: throw Fail(p, $"unknown member '{member.Name}'; expected position or size");
                }
            }
            return new BoundsInt(position, size);
        }

        static int ToLayerMask(SerializedProperty p, JToken v)
        {
            if (v.Type == JTokenType.Integer) return unchecked((int)(long)ToInteger(p, v, int.MinValue, uint.MaxValue));
            IEnumerable<string> names;
            if (v.Type == JTokenType.String)
            {
                var text = ((string)v).Trim();
                if (text == "Everything") return -1;
                if (text == "Nothing" || text.Length == 0) return 0;
                names = text.Split('|', ',');
            }
            else if (v is JArray array && array.All(t => t.Type == JTokenType.String)) names = array.Select(t => (string)t);
            else throw Expect(p, "a layer mask: a number, layer names (\"Default|Water\" or [\"Default\"]), \"Everything\" or \"Nothing\"", v);

            var mask = 0;
            foreach (var name in names.Select(n => n.Trim()).Where(n => n.Length > 0))
            {
                var layer = LayerMask.NameToLayer(name);
                if (layer < 0) throw Fail(p, $"unknown layer '{name}'; layers: {string.Join(", ", LayerNames())}");
                mask |= 1 << layer;
            }
            return mask;
        }

        public static IEnumerable<string> LayerNames() =>
            Enumerable.Range(0, 32).Select(LayerMask.LayerToName).Where(n => !string.IsNullOrEmpty(n));

        static void WriteEnum(SerializedProperty p, JToken v)
        {
            var type = EnumType(p);
            if (type != null && IsFlags(type))
            {
                WriteFlags(p, v, type);
                return;
            }
            var names = p.enumNames;
            var allowed = type != null ? EnumValues(type) : string.Join(", ", names);
            if (v.Type == JTokenType.Integer)
            {
                var number = (long)ToInteger(p, v, int.MinValue, uint.MaxValue);
                // Without the C# type the property itself tells: a value no member has gives enumValueIndex -1.
                var defined = type != null ? Enum.IsDefined(type, Enum.ToObject(type, number)) : SetAndCheck(p, number);
                if (!defined) throw Fail(p, $"{number} is not a value of this enum; expected one of {allowed}");
                p.intValue = unchecked((int)number);
                return;
            }
            if (v.Type == JTokenType.String)
            {
                var text = ((string)v).Trim();
                var index = Array.FindIndex(names, n => string.Equals(n, text, StringComparison.OrdinalIgnoreCase));
                if (index < 0) index = Array.FindIndex(p.enumDisplayNames, n => string.Equals(n, text, StringComparison.OrdinalIgnoreCase));
                if (index >= 0)
                {
                    p.enumValueIndex = index;
                    return;
                }
            }
            throw Fail(p, $"expected one of {allowed} (name or number), got {Show(v)}");
        }

        static bool SetAndCheck(SerializedProperty p, long number)
        {
            var before = p.intValue;
            p.intValue = unchecked((int)number);
            var defined = p.enumValueIndex >= 0;
            p.intValue = before;
            return defined;
        }

        /// <summary>A [Flags] enum: "A|B", "A, B", ["A","B"], a name, or a number without unknown bits.</summary>
        static void WriteFlags(SerializedProperty p, JToken v, Type type)
        {
            long all = 0;
            foreach (var value in Enum.GetValues(type)) all |= Convert.ToInt64(value, CultureInfo.InvariantCulture);
            long result;
            if (v.Type == JTokenType.Integer)
            {
                result = (long)ToInteger(p, v, int.MinValue, uint.MaxValue);
                if ((result & ~all) != 0 && result != -1)
                    throw Fail(p, $"{result} has bits that are not flags of {type.Name} ({EnumValues(type)})");
            }
            else
            {
                IEnumerable<string> parts;
                if (v.Type == JTokenType.String) parts = ((string)v).Split('|', ',');
                else if (v is JArray array && array.All(t => t.Type == JTokenType.String)) parts = array.Select(t => (string)t);
                else throw Expect(p, $"flags of {type.Name}: \"A|B\", [\"A\",\"B\"] or a number ({EnumValues(type)})", v);
                result = 0;
                foreach (var part in parts.Select(s => s.Trim()).Where(s => s.Length > 0))
                {
                    var name = Enum.GetNames(type).FirstOrDefault(n => string.Equals(n, part, StringComparison.OrdinalIgnoreCase))
                               ?? throw Fail(p, $"unknown flag '{part}'; flags of {type.Name}: {EnumValues(type)}");
                    result |= Convert.ToInt64(Enum.Parse(type, name), CultureInfo.InvariantCulture);
                }
            }
            p.intValue = unchecked((int)result);
        }

        /// <summary>A member of <typeparamref name="T"/> by name, or an error listing the names.</summary>
        static T EnumMember<T>(SerializedProperty p, JToken token, string what) where T : struct, Enum
        {
            if (token.Type == JTokenType.String)
            {
                var name = Enum.GetNames(typeof(T)).FirstOrDefault(n => string.Equals(n, ((string)token).Trim(), StringComparison.OrdinalIgnoreCase));
                if (name != null) return (T)Enum.Parse(typeof(T), name);
            }
            throw Fail(p, $"'{what}' must be one of {string.Join(", ", Enum.GetNames(typeof(T)))}, got {Show(token)}");
        }

        const string CurveShape = "{keys:[{time,value,inTangent?,outTangent?}], preWrapMode?, postWrapMode?}";

        static AnimationCurve ToCurve(SerializedProperty p, JToken v, AnimationCurve current)
        {
            var keysToken = v is JObject obj ? obj["keys"] : v as JArray;
            if (!(keysToken is JArray keys)) throw Expect(p, CurveShape, v);
            if (v is JObject members)
                foreach (var member in members.Properties())
                    if (member.Name != "keys" && member.Name != "preWrapMode" && member.Name != "postWrapMode")
                        throw Fail(p, $"unknown member '{member.Name}'; expected {CurveShape}");
            if (keys.Count > MaxArraySize) throw Fail(p, $"more than {MaxArraySize} keys");
            var frames = new List<Keyframe>();
            for (var i = 0; i < keys.Count; i++)
            {
                if (!(keys[i] is JObject k) || k["time"] == null || k["value"] == null)
                    throw Fail(p, $"keys[{i}] must be an object with time and value, got {Show(keys[i])}");
                frames.Add(new Keyframe(Number(p, k["time"], $"keys[{i}].time"), Number(p, k["value"], $"keys[{i}].value"),
                    k["inTangent"] == null ? 0 : Number(p, k["inTangent"], $"keys[{i}].inTangent"),
                    k["outTangent"] == null ? 0 : Number(p, k["outTangent"], $"keys[{i}].outTangent")));
            }
            var curve = new AnimationCurve(frames.ToArray());
            if (current != null)
            {
                curve.preWrapMode = current.preWrapMode;
                curve.postWrapMode = current.postWrapMode;
            }
            if (v is JObject o)
            {
                if (o["preWrapMode"] != null) curve.preWrapMode = EnumMember<WrapMode>(p, o["preWrapMode"], "preWrapMode");
                if (o["postWrapMode"] != null) curve.postWrapMode = EnumMember<WrapMode>(p, o["postWrapMode"], "postWrapMode");
            }
            return curve;
        }

        const string GradientShape = "{colorKeys:[{time,color}], alphaKeys?:[{time,alpha}], mode?}";
        const int MaxGradientKeys = 8;

        static Gradient ToGradient(SerializedProperty p, JToken v)
        {
            if (!(v is JObject obj) || !(obj["colorKeys"] is JArray colors)) throw Expect(p, GradientShape, v);
            foreach (var member in obj.Properties())
                if (member.Name != "colorKeys" && member.Name != "alphaKeys" && member.Name != "mode")
                    throw Fail(p, $"unknown member '{member.Name}'; expected {GradientShape}");
            var alphas = obj["alphaKeys"];
            if (alphas != null && !(alphas is JArray)) throw Fail(p, $"'alphaKeys' must be an array of {{time, alpha}}, got {Show(alphas)}");
            if (colors.Count == 0 || colors.Count > MaxGradientKeys || alphas is JArray a && (a.Count == 0 || a.Count > MaxGradientKeys))
                throw Fail(p, $"a gradient has 1…{MaxGradientKeys} color keys and 1…{MaxGradientKeys} alpha keys");

            JObject Key(JArray array, int i, string list, string field)
            {
                if (array[i] is JObject key && key[field] != null) return key;
                throw Fail(p, $"{list}[{i}] must be an object {{time, {field}}}, got {Show(array[i])}");
            }
            float Time(JObject key, string what) => key["time"] == null ? 0 : Number(p, key["time"], what);

            var colorKeys = colors.Select((_, i) =>
            {
                var key = Key(colors, i, "colorKeys", "color");
                return new GradientColorKey(ToColor(p, key["color"], UnityEngine.Color.white), Time(key, $"colorKeys[{i}].time"));
            }).ToArray();
            var alphaKeys = alphas is JArray alphaArray
                ? alphaArray.Select((_, i) =>
                {
                    var key = Key(alphaArray, i, "alphaKeys", "alpha");
                    return new GradientAlphaKey(Number(p, key["alpha"], $"alphaKeys[{i}].alpha"), Time(key, $"alphaKeys[{i}].time"));
                }).ToArray()
                : new[] { new GradientAlphaKey(1, 0), new GradientAlphaKey(1, 1) };
            var gradient = new Gradient();
            gradient.SetKeys(colorKeys, alphaKeys);
            if (obj["mode"] != null) gradient.mode = EnumMember<GradientMode>(p, obj["mode"], "mode");
            return gradient;
        }

        static void WriteArray(SerializedProperty p, JToken v)
        {
            if (v is JObject obj)
            {
                if (obj.Count != 1 || obj["size"] == null) throw Expect(p, "a JSON array, or {\"size\": n} to resize", v);
                p.arraySize = (int)ToInteger(p, obj["size"], 0, MaxArraySize);
                return;
            }
            if (!(v is JArray array)) throw Expect(p, "a JSON array, or {\"size\": n} to resize", v);
            if (array.Count > MaxArraySize) throw Fail(p, $"more than {MaxArraySize} elements");
            p.arraySize = array.Count;
            for (var i = 0; i < array.Count; i++) Write(p.GetArrayElementAtIndex(i), array[i]);
        }

        static void WriteFixedBuffer(SerializedProperty p, JToken v)
        {
            if (!(v is JArray array)) throw Expect(p, "a JSON array", v);
            if (array.Count > p.fixedBufferSize) throw Fail(p, $"the fixed buffer holds {p.fixedBufferSize} elements");
            for (var i = 0; i < array.Count; i++) Write(p.GetFixedBufferElementAtIndex(i), array[i]);
        }

        static void WriteChildren(SerializedProperty p, JToken v)
        {
            if (!(v is JObject obj)) throw Expect(p, $"an object with fields {string.Join(", ", ChildNames(p.serializedObject, p))}", v);
            foreach (var member in obj.Properties())
            {
                if (member.Name == "$type") continue;
                if (member.Name == "…") RejectMarker(p, BudgetMarker);
                var child = p.FindPropertyRelative(member.Name) ?? p.FindPropertyRelative(UnityName(member.Name));
                if (child == null)
                    throw Fail(p, $"no field '{member.Name}'; fields: {string.Join(", ", ChildNames(p.serializedObject, p))}");
                Write(child, member.Value);
            }
        }

        static void WriteManagedReference(SerializedProperty p, JToken v)
        {
            if (v.Type == JTokenType.Null)
            {
                p.managedReferenceValue = null;
                return;
            }
            if (string.IsNullOrEmpty(p.managedReferenceFullTypename))
                throw Fail(p, "the [SerializeReference] field is null; create the instance with run_csharp, then set its fields here");
            if (v is JObject obj && obj["$type"] is JValue type && (string)type != ManagedTypeName(p))
                throw Fail(p, $"the field holds a {ManagedTypeName(p)}; changing the type ({type}) needs run_csharp");
            WriteChildren(p, v);
        }

        static void WriteReference(SerializedProperty p, JToken v)
        {
            if (v.Type == JTokenType.Null)
            {
                p.objectReferenceValue = null;
                return;
            }
            JToken target = v;
            string wantedType = null;
            if (v is JObject obj)
            {
                if (obj["ref"] == null) throw Expect(p, "null, a target (path or id) or {\"ref\": target}", v);
                target = obj["ref"];
                wantedType = (string)obj["type"];
            }
            var resolved = Targets.Resolve(target, p.propertyPath);
            var value = Coerce(p, resolved, wantedType);
            RejectCrossContainer(p, value);
            p.objectReferenceValue = value;
            if (p.objectReferenceValue != value)
            {
                var why = EditorUtility.IsPersistent(p.serializedObject.targetObject) && !EditorUtility.IsPersistent(value)
                    ? " (an asset cannot reference a scene object)"
                    : "";
                throw Fail(p, $"Unity rejected {Targets.Describe(value)} for this {FieldTypeName(p) ?? "object"} field{why}");
            }
        }

        /// <summary>
        /// Scene objects can only be referenced from the same scene (or the same Prefab Mode contents): Unity accepts
        /// such a reference in memory and drops it on save ("Cross scene references are not supported").
        /// </summary>
        static void RejectCrossContainer(SerializedProperty p, Object value)
        {
            var owner = p.serializedObject.targetObject;
            var ownerGo = owner as GameObject ?? (owner as Component)?.gameObject;
            var valueGo = value as GameObject ?? (value as Component)?.gameObject;
            if (ownerGo == null || valueGo == null || EditorUtility.IsPersistent(ownerGo) || EditorUtility.IsPersistent(valueGo)) return;
            if (ownerGo.scene == valueGo.scene) return;
            var ownerStage = PrefabStageUtility.GetPrefabStage(ownerGo);
            var valueStage = PrefabStageUtility.GetPrefabStage(valueGo);
            if (ownerStage != null)
                throw Fail(p, $"{Targets.Describe(value)} is outside the prefab open in Prefab Mode ({ownerStage.assetPath}); a prefab can " +
                              "only reference its own objects and assets (Unity would drop the reference on save)");
            if (valueStage != null)
                throw Fail(p, $"{Targets.Describe(value)} is in Prefab Mode ({valueStage.assetPath}); a scene object cannot reference it");
            throw Fail(p, $"{Targets.Describe(value)} is in scene '{Targets.SceneLabel(valueGo.scene)}', the field's object in " +
                          $"'{Targets.SceneLabel(ownerGo.scene)}'; Unity does not save references between scenes");
        }

        // Types by short or full name, cached for the domain: an array of references would otherwise scan every
        // UnityEngine.Object type once per element.
        static readonly Dictionary<string, List<Type>> TypesByName = new Dictionary<string, List<Type>>(StringComparer.Ordinal);

        static List<Type> ObjectTypesNamed(string name)
        {
            if (TypesByName.TryGetValue(name, out var types)) return types;
            types = TypeCache.GetTypesDerivedFrom<Object>().Append(typeof(Object)).Where(t => t.Name == name || t.FullName == name).Distinct().ToList();
            TypesByName[name] = types;
            return types;
        }

        /// <summary>The object of the field's type that <paramref name="obj"/> stands for: a component of a GameObject, a sprite of a texture...</summary>
        static Object Coerce(SerializedProperty p, Object obj, string wantedType)
        {
            var fieldTypeName = FieldTypeName(p);
            var fieldTypes = fieldTypeName == null ? new List<Type>() : ObjectTypesNamed(fieldTypeName);
            if (!string.IsNullOrEmpty(wantedType))
            {
                var narrowed = ObjectTypesNamed(wantedType);
                if (narrowed.Count > 0) fieldTypes = fieldTypes.Count == 0 ? narrowed : narrowed.Where(n => fieldTypes.Any(f => f.IsAssignableFrom(n))).DefaultIfEmpty(narrowed[0]).ToList();
            }
            if (fieldTypes.Count == 0 || fieldTypes.Any(t => t.IsInstanceOfType(obj))) return obj;

            var go = obj as GameObject ?? (obj as Component)?.gameObject;
            if (go != null)
            {
                if (fieldTypes.Contains(typeof(GameObject))) return go;
                foreach (var component in go.GetComponents<Component>())
                    if (component != null && fieldTypes.Any(t => t.IsInstanceOfType(component))) return component;
            }
            var path = AssetDatabase.GetAssetPath(obj);
            if (!string.IsNullOrEmpty(path))
                foreach (var sub in AssetDatabase.LoadAllAssetsAtPath(path))
                    if (sub != null && fieldTypes.Any(t => t.IsInstanceOfType(sub))) return sub;
            throw Fail(p, $"the field holds a {fieldTypeName}; {Targets.Describe(obj)} is a {obj.GetType().Name}" +
                          (go != null ? " without such a component" : ""));
        }

        /// <summary>"PPtr&lt;$Material&gt;" / "PPtr&lt;Material&gt;" → "Material".</summary>
        internal static string FieldTypeName(SerializedProperty p)
        {
            var type = p.type ?? "";
            if (!type.StartsWith("PPtr<", StringComparison.Ordinal) || !type.EndsWith(">", StringComparison.Ordinal)) return null;
            return type.Substring(5, type.Length - 6).TrimStart('$');
        }

        static PropertyValueException Fail(SerializedProperty p, string message) =>
            new PropertyValueException($"{ToFriendlyPath(p.propertyPath)}: {message}");

        static PropertyValueException Expect(SerializedProperty p, string expected, JToken got) =>
            Fail(p, $"expected {expected}, got {Show(got)}");

        static string Show(JToken token)
        {
            var text = token.ToString(Newtonsoft.Json.Formatting.None);
            return text.Length > 80 ? text.Substring(0, 80) + "…" : text;
        }
    }
}
