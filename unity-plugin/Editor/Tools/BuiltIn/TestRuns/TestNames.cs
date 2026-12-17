using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace Kensei.UnityMcp.Tools.BuiltIn
{
    /// <summary>
    /// Whether a run_tests filter value is a test's full name, found by reflection over the loaded assemblies (the
    /// Test Framework's own test list is built asynchronously). NUnit names a test Namespace.Class.Method (a nested
    /// class as Outer+Inner); a parameterized fixture or a generic class has another name, and is then not found.
    /// </summary>
    internal static class TestNames
    {
        const BindingFlags Methods = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.FlattenHierarchy;

        // Every NUnit test attribute ([Test], [TestCase], [TestCaseSource], [UnityTest], [Theory]) builds tests through
        // one of these. Matched by name: the plugin does not reference nunit.framework.
        static readonly HashSet<string> BuilderInterfaces = new HashSet<string>
        {
            "NUnit.Framework.Interfaces.ISimpleTestBuilder",
            "NUnit.Framework.Interfaces.ITestBuilder",
        };

        public static bool IsTestMethod(string fullName, IEnumerable<Assembly> assemblies)
        {
            if (string.IsNullOrWhiteSpace(fullName)) return false;
            var dot = fullName.LastIndexOf('.');
            if (dot <= 0 || dot == fullName.Length - 1) return false;
            var typeName = fullName.Substring(0, dot);
            var methodName = fullName.Substring(dot + 1);
            foreach (var assembly in assemblies)
            {
                if (assembly.IsDynamic) continue;
                Type type;
                try
                {
                    type = assembly.GetType(typeName, false);
                }
                catch (Exception)
                {
                    continue;
                }
                if (type == null || type.IsAbstract && !type.IsSealed || type.ContainsGenericParameters) continue;
                try
                {
                    if (type.GetMethods(Methods).Any(m => m.Name == methodName && IsTest(m))) return true;
                }
                catch (Exception)
                {
                    // A type whose members cannot be loaded is no test.
                }
            }
            return false;
        }

        static bool IsTest(MethodInfo method) =>
            method.GetCustomAttributes(true).Any(a => a.GetType().GetInterfaces().Any(i => BuilderInterfaces.Contains(i.FullName)));
    }
}
