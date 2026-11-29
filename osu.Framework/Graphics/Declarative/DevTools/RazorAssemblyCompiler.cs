// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Security;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components;
using osu.Framework.Logging;

namespace osu.Framework.Graphics.Declarative.DevTools
{
    /// <summary>
    /// Compiles a set of <c>.razor</c> files into an in-memory assembly by generating a throwaway Razor SDK project that
    /// references the currently loaded game/framework assemblies (no NuGet restore), and running <c>dotnet build</c>.
    /// Shared by skin component compilation and the dev-mode <c>.razor</c> hot reload.
    /// </summary>
    /// <remarks>
    /// Requires the .NET SDK on the machine, and runs arbitrary code from the compiled files with full trust.
    /// </remarks>
    public static class RazorAssemblyCompiler
    {
        public readonly record struct SourceFile(string RelativePath, string Content);

        public static async Task<byte[]> CompileAsync(string assemblyName, string rootNamespace, IReadOnlyList<SourceFile> files, CancellationToken ct)
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "torii-razor-compile", $"{assemblyName}_{Guid.NewGuid():N}");

            try
            {
                Directory.CreateDirectory(tempDir);

                var relPaths = new List<string>();
                foreach (var file in files)
                {
                    string dest = Path.Combine(tempDir, file.RelativePath);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    await File.WriteAllTextAsync(dest, file.Content, ct).ConfigureAwait(false);
                    relPaths.Add(file.RelativePath);
                }

                string csprojPath = Path.Combine(tempDir, $"{assemblyName}.csproj");
                await File.WriteAllTextAsync(csprojPath, buildProject(assemblyName, rootNamespace, relPaths), ct).ConfigureAwait(false);

                await runBuildAsync(csprojPath, ct).ConfigureAwait(false);

                string dllPath = Path.Combine(tempDir, "bin", "Debug", "net10.0", $"{assemblyName}.dll");
                return await File.ReadAllBytesAsync(dllPath, ct).ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    if (Directory.Exists(tempDir))
                        Directory.Delete(tempDir, recursive: true);
                }
                catch
                {
                    // Best effort.
                }
            }
        }

        private static string buildProject(string assemblyName, string rootNamespace, IEnumerable<string> razorFiles)
        {
            var refPaths = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (asm.IsDynamic || string.IsNullOrEmpty(asm.Location) || !File.Exists(asm.Location))
                    continue;

                // Never reference collectible (previously compiled) assemblies.
                if (AssemblyLoadContext.GetLoadContext(asm)?.IsCollectible == true)
                    continue;

                string fileName = Path.GetFileName(asm.Location);
                if (fileName.StartsWith("osu.", StringComparison.OrdinalIgnoreCase)
                    || fileName.StartsWith("osuTK", StringComparison.OrdinalIgnoreCase)
                    || fileName.StartsWith("Microsoft.AspNetCore.Components", StringComparison.OrdinalIgnoreCase)
                    || fileName.StartsWith("Microsoft.Extensions.", StringComparison.OrdinalIgnoreCase)
                    || fileName.StartsWith("JetBrains.", StringComparison.OrdinalIgnoreCase))
                {
                    refPaths.Add(asm.Location);
                }
            }

            var csproj = new StringBuilder();
            csproj.AppendLine("<Project Sdk=\"Microsoft.NET.Sdk.Razor\">");
            csproj.AppendLine("  <PropertyGroup>");
            csproj.AppendLine("    <TargetFramework>net10.0</TargetFramework>");
            csproj.AppendLine($"    <AssemblyName>{SecurityElement.Escape(assemblyName)}</AssemblyName>");
            csproj.AppendLine($"    <RootNamespace>{SecurityElement.Escape(rootNamespace)}</RootNamespace>");
            csproj.AppendLine("    <Nullable>enable</Nullable>");
            csproj.AppendLine("    <LangVersion>14.0</LangVersion>");
            csproj.AppendLine("    <AddRazorSupportForMvc>false</AddRazorSupportForMvc>");
            csproj.AppendLine("    <StaticWebAssetsEnabled>false</StaticWebAssetsEnabled>");
            csproj.AppendLine("    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>");
            csproj.AppendLine("    <EnableDefaultRazorComponentItems>false</EnableDefaultRazorComponentItems>");
            csproj.AppendLine("    <ProduceReferenceAssembly>false</ProduceReferenceAssembly>");
            csproj.AppendLine("    <NoWarn>CS1591;CS8618;CS8602;CS8604</NoWarn>");
            csproj.AppendLine("  </PropertyGroup>");
            csproj.AppendLine("  <ItemGroup>");
            foreach (string r in refPaths)
                csproj.AppendLine($"    <Reference Include=\"{SecurityElement.Escape(r)}\" />");
            csproj.AppendLine("  </ItemGroup>");
            csproj.AppendLine("  <ItemGroup>");
            foreach (string rel in razorFiles)
                csproj.AppendLine($"    <RazorComponent Include=\"{SecurityElement.Escape(rel)}\" />");
            csproj.AppendLine("  </ItemGroup>");
            csproj.AppendLine("</Project>");
            return csproj.ToString();
        }

        private static async Task runBuildAsync(string csprojPath, CancellationToken ct)
        {
            var psi = new ProcessStartInfo("dotnet")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            psi.ArgumentList.Add("build");
            psi.ArgumentList.Add(csprojPath);
            psi.ArgumentList.Add("--nologo");
            psi.ArgumentList.Add("-v");
            psi.ArgumentList.Add("q");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("Debug");

            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start `dotnet build` (is the .NET SDK installed?)");

            // Read both streams concurrently so neither pipe can fill up and deadlock the build.
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var stderrTask = proc.StandardError.ReadToEndAsync(CancellationToken.None);

            try
            {
                await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    proc.Kill(entireProcessTree: true);
                }
                catch
                {
                    // Already exited.
                }

                throw;
            }

            string stdout = await stdoutTask.ConfigureAwait(false);
            string stderr = await stderrTask.ConfigureAwait(false);

            if (proc.ExitCode != 0)
            {
                string err = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
                throw new InvalidOperationException($"Razor compile error: {err.Trim()}");
            }
        }

        /// <summary>
        /// Clears Blazor's per-component-type reflection caches. They hold strong references to component types, which would
        /// otherwise keep every unloaded collectible <see cref="AssemblyLoadContext"/> alive after each recompile.
        /// (Blazor only clears them itself under .NET Hot Reload.)
        /// </summary>
        public static void ClearBlazorTypeCaches()
        {
            var asm = typeof(ComponentBase).Assembly;

            foreach (string typeName in new[]
                     {
                         "Microsoft.AspNetCore.Components.ComponentFactory",
                         "Microsoft.AspNetCore.Components.DefaultComponentActivator",
                         "Microsoft.AspNetCore.Components.Reflection.ComponentProperties",
                     })
            {
                try
                {
                    var type = asm.GetType(typeName);
                    if (type == null) continue;

                    foreach (var method in type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                    {
                        if (method.Name != "ClearCache")
                            continue;

                        // Signature differs between versions (no args, or Type[]? updatedTypes) — pass nulls for everything.
                        method.Invoke(null, new object?[method.GetParameters().Length]);
                    }
                }
                catch (Exception ex)
                {
                    Logger.Log($"[DeclarativeUI] Could not clear Blazor cache {typeName}: {ex.Message}", LoggingTarget.Runtime, LogLevel.Debug);
                }
            }
        }
    }
}
