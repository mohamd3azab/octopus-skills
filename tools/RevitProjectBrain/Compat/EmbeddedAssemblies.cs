#if NETFRAMEWORK
// OctopusMcp.exe and the setup on .NET Framework 4.8 (docs/REVIT_VERSIONS.md): each is one file. The libraries it needs
// (System.Text.Json and the ones it uses) are inside it as resources, packed by Compat/EmbedDependencies.targets, and
// loaded from there the first time .NET asks for them. Not in the add-in: Revit loads its libraries from its folder.
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace System.Runtime.CompilerServices
{
    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    internal sealed class ModuleInitializerAttribute : Attribute { }
}

namespace RevitProjectBrain.Compat
{
    internal static class EmbeddedAssemblies
    {
        public const string Prefix = "embedded/";
        private static readonly Dictionary<string, Assembly> Loaded = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Runs before Main, so the handler is in place before any method that uses these libraries compiles.</summary>
        [ModuleInitializer]
        internal static void Install() => AppDomain.CurrentDomain.AssemblyResolve += (_, request) => Resolve(request.Name);

        /// <summary>
        /// The packed library of this name, whatever version was asked for: that stands in for the binding redirects
        /// a .config file would carry. A library already loaded is given again, so every part uses the same one.
        /// </summary>
        internal static Assembly? Resolve(string requested)
        {
            var name = new AssemblyName(requested).Name;
            if (name is null) return null;
            lock (Loaded)
            {
                if (Loaded.TryGetValue(name, out var known)) return known;
                foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                    if (string.Equals(assembly.GetName().Name, name, StringComparison.OrdinalIgnoreCase)) return Loaded[name] = assembly;
                return Image(name) is { } bytes ? Loaded[name] = Assembly.Load(bytes) : null;
            }
        }

        /// <summary>The bytes of a packed library, or null when this program does not carry it.</summary>
        internal static byte[]? Image(string name)
        {
            using var stream = typeof(EmbeddedAssemblies).Assembly.GetManifestResourceStream(Prefix + name + ".dll");
            if (stream is null) return null;
            var bytes = new byte[stream.Length];
            var read = 0;
            while (read < bytes.Length) read += stream.Read(bytes, read, bytes.Length - read);
            return bytes;
        }
    }
}
#endif
