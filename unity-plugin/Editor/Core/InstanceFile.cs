using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Kensei.UnityMcp
{
    /// <summary>
    /// ~/.kensei-unity-mcp/instances/&lt;id&gt;.json — how the bridge finds this Editor. It holds the auth token,
    /// so the directory is 0700 and the file 0600 (set before any content is written), replaced atomically.
    /// </summary>
    internal static class InstanceFile
    {
        public static string Directory => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".kensei-unity-mcp", "instances");

        /// <summary>First 12 hex chars of SHA-1 of the project path (no trailing slash).</summary>
        public static string IdFor(string projectPath) => Json.Sha1Hex(projectPath.TrimEnd('/', '\\')).Substring(0, 12);

        public static string PathFor(string id) => Path.Combine(Directory, id + ".json");

        public static void Write(string id, JObject content)
        {
            var root = Path.GetDirectoryName(Directory);
            System.IO.Directory.CreateDirectory(root);
            System.IO.Directory.CreateDirectory(Directory);
            Chmod(root, 0x1C0);       // 0700
            Chmod(Directory, 0x1C0);  // 0700

            var target = PathFor(id);
            var temp = $"{target}.{Guid.NewGuid():N}.tmp";
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
                {
                    if (!Chmod(temp, 0x180)) // 0600, before the token is written
                        throw new IOException($"cannot restrict permissions of {temp}");
                    var bytes = new UTF8Encoding(false).GetBytes(content.ToString(Formatting.Indented));
                    stream.Write(bytes, 0, bytes.Length);
                }
                if (File.Exists(target)) File.Replace(temp, target, null);
                else File.Move(temp, target);
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
        }

        public static void Delete(string id)
        {
            var path = PathFor(id);
            if (File.Exists(path)) File.Delete(path);
        }

        /// <summary>No-op (true) on Windows, where the user profile is already private.</summary>
        static bool Chmod(string path, uint mode)
        {
            if (Environment.OSVersion.Platform != PlatformID.Unix && Environment.OSVersion.Platform != PlatformID.MacOSX) return true;
            try { return chmod(path, mode) == 0; }
            catch (DllNotFoundException) { return false; }
            catch (EntryPointNotFoundException) { return false; }
        }

        [DllImport("libc", SetLastError = true)]
        static extern int chmod(string path, uint mode);
    }
}
