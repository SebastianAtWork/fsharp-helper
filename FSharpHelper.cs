using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using Godot;
using gdUnit4.addons.gdUnit4.src.dotnet;

#nullable enable

namespace testfsharpconnect.Editor;

[Tool]
public partial class FSharpHelper : EditorPlugin
{
    private EditorFileSystem? editorFileSystem;
    private bool registrationSucceeded;

    public override void _EnterTree()
    {
        editorFileSystem = EditorInterface.Singleton.GetResourceFilesystem();
        if (editorFileSystem != null)
        {
            editorFileSystem.FilesystemChanged += OnFilesystemChanged;
        }

        RegistrationHelper.EnsureGdUnitBridgeClean("enter-tree");
        TryRegisterShims("enter-tree");
    }

    public override void _ExitTree()
    {
        if (editorFileSystem != null)
        {
            editorFileSystem.FilesystemChanged -= OnFilesystemChanged;
            editorFileSystem = null;
        }
    }

    private void OnFilesystemChanged()
    {
        if (registrationSucceeded)
            return;

        RegistrationHelper.EnsureGdUnitBridgeClean("filesystem-changed");
        TryRegisterShims("filesystem-changed");
    }

    private void TryRegisterShims(string reason)
    {
        if (registrationSucceeded)
            return;

        try
        {
            var assembly = RegistrationHelper.LoadTestShimAssembly(out var resolvedPath);
            if (assembly == null)
            {
                GD.Print($"[FSharpTestShimLoader] Shim assembly not found ({reason}).");
                return;
            }

            if (!RegistrationHelper.TryRegisterTestShims(assembly, reason))
            {
                GD.PushError("[FSharpTestShimLoader] Failed to register test shims with ScriptManagerBridge.");
                return;
            }

            registrationSucceeded = true;
            GD.Print($"[FSharpTestShimLoader] Registered shims from '{resolvedPath}'.");
        }
        catch (Exception ex)
        {
            GD.PushError($"[FSharpTestShimLoader] Failed to register shims: {ex.Message}");
        }
    }

    private static class RegistrationHelper
    {
        private const string ScriptManagerBridgeTypeName = "Godot.Bridge.ScriptManagerBridge, GodotSharp";
        private const string GdUnitBridgeTypeName = "GdUnit4.GdUnit4NetApiGodotBridge, GdUnit4Api";
        private const string GdUnitBridgePath = "res://addons/gdUnit4/src/dotnet/GdUnit4CSharpApi.cs";
        private const string TestShimAssemblyName = "fsharp.TestShims";
        private const string TestShimScriptPathPrefix = "res://fsharp/TestShims/";

        private static readonly string[] TypeNameCandidates =
        {
            GdUnitBridgeTypeName,
            "GdUnit4.GdUnit4NetApiGodotBridge"
        };

        private static readonly string[] TestShimAssemblyCandidates =
        {
            "res://fsharp/TestShims/.godot/mono/temp/bin/Debug/fsharp.TestShims.dll",
            "res://fsharp/TestShims/bin/Debug/net9.0/fsharp.TestShims.dll",
            "res://fsharp/TestShims/bin/Release/net9.0/fsharp.TestShims.dll"
        };

        private static readonly object ResolutionLock = new();
        private static readonly HashSet<string> ResolutionDirectories = new(StringComparer.OrdinalIgnoreCase);
        private static bool resolutionHandlerRegistered;

        internal static void EnsureGdUnitBridgeClean(string reason)
        {
            try
            {
                EnsureDefaultResolutionDirectories();

                var scriptManagerBridgeType = Type.GetType(ScriptManagerBridgeTypeName, throwOnError: false);
                var gdUnitBridgeType = ResolveGdUnitBridgeType();
                var gdUnitScriptType = typeof(gdUnit4.addons.gdUnit4.src.dotnet.GdUnit4CSharpApi);
                if (scriptManagerBridgeType == null || gdUnitBridgeType == null)
                    return;

                if (RemoveFromScriptTypeBiMap(scriptManagerBridgeType, gdUnitBridgeType))
                {
                    GD.Print($"[FSharpTestShimLoader] Cleared ScriptTypeBiMap entry for GdUnit bridge ({reason}).");
                }

                if (RemoveFromScriptTypeBiMap(scriptManagerBridgeType, gdUnitScriptType))
                {
                    GD.Print($"[FSharpTestShimLoader] Cleared ScriptTypeBiMap entry for GdUnit script ({reason}).");
                }

                if (EnsurePathTypeMapping(scriptManagerBridgeType, gdUnitScriptType, GdUnitBridgePath))
                {
                    GD.Print($"[FSharpTestShimLoader] Ensured PathTypeBiMap entry for GdUnit bridge ({reason}).");
                }

                RemoveNonGodotShimEntries(scriptManagerBridgeType);

                ScriptManagerBridgeInvoker.TryLookupScripts(gdUnitBridgeType.Assembly);
                ScriptManagerBridgeInvoker.TryLookupScripts(gdUnitScriptType.Assembly);

                GD.Print($"[FSharpTestShimLoader] Script lookup refreshed for GdUnit bridge ({reason}).");
            }
            catch (Exception ex)
            {
                GD.PushError($"[FSharpTestShimLoader] Failed to reconcile GdUnit4 registration: {ex.Message}");
            }
        }

        internal static Assembly? LoadTestShimAssembly(out string? resolvedPath)
        {
            resolvedPath = null;

            var loaded = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a =>
                string.Equals(a.GetName().Name, TestShimAssemblyName, StringComparison.OrdinalIgnoreCase));
            if (loaded != null)
            {
                resolvedPath = loaded.Location;
                RegisterResolutionDirectory(Path.GetDirectoryName(resolvedPath));
                return loaded;
            }

            foreach (var candidate in TestShimAssemblyCandidates)
            {
                var absolute = ProjectSettings.GlobalizePath(candidate);
                if (!File.Exists(absolute))
                    continue;

                try
                {
                    resolvedPath = absolute;
                    RegisterResolutionDirectory(Path.GetDirectoryName(absolute));
                    return AssemblyLoadContext.Default.LoadFromAssemblyPath(absolute);
                }
                catch (Exception ex)
                {
                    GD.PrintErr($"[FSharpTestShimLoader] Failed to load '{absolute}': {ex.Message}");
                }
            }

            return null;
        }

        internal static bool TryRegisterTestShims(Assembly assembly, string reason)
        {
            var scriptManagerBridgeType = Type.GetType(ScriptManagerBridgeTypeName, throwOnError: false);
            if (scriptManagerBridgeType == null)
            {
                GD.PrintErr("[FSharpTestShimLoader] ScriptManagerBridge type not found.");
                return false;
            }

            EnsureDefaultResolutionDirectories();

            var registeredAny = false;
            var registeredCount = 0;

            Type[] types;
            try
            {
                types = assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException typeLoadEx)
            {
                foreach (var loaderEx in typeLoadEx.LoaderExceptions.Where(e => e != null))
                    GD.PrintErr($"[FSharpTestShimLoader] LoaderException: {loaderEx!.Message}");
                return false;
            }

            foreach (var type in types)
            {
                if (!IsTestShimType(type))
                    continue;

                if (!HasGodotObjectBase(type))
                {
                    GD.Print($"[FSharpTestShimLoader] Skipping shim '{type.FullName}' because it is not a GodotObject.");
                    continue;
                }

                var scriptPath = ComputeTestShimScriptPath(type.FullName!);
                if (scriptPath == null)
                    continue;

                try
                {
                    RemoveFromScriptTypeBiMap(scriptManagerBridgeType, type);
                    EnsurePathTypeMapping(scriptManagerBridgeType, type, scriptPath);
                    registeredAny = true;
                    registeredCount++;
                }
                catch (Exception ex)
                {
                    GD.PrintErr($"[FSharpTestShimLoader] Failed to register '{type.FullName}': {ex.Message}");
                }
            }

            if (!registeredAny)
            {
                GD.Print("[FSharpTestShimLoader] No Godot-compatible shim types detected; skipping ScriptManagerBridge registration.");
                return true;
            }

            if (!ScriptManagerBridgeInvoker.TryLookupScripts(assembly))
            {
                GD.PrintErr("[FSharpTestShimLoader] LookupScriptsInAssembly invocation failed for shim assembly.");
                return false;
            }

            GD.Print($"[FSharpTestShimLoader] Godot bridge refreshed for {registeredCount} test shims ({reason}).");
            return true;
        }

        private static Type? ResolveGdUnitBridgeType()
        {
            var type = Type.GetType(GdUnitBridgeTypeName, throwOnError: false);
            if (type != null)
                return type;

            return TypeNameCandidates
                .Select(name => Type.GetType(name, throwOnError: false))
                .FirstOrDefault(candidate => candidate != null);
        }

        private static bool RemoveFromScriptTypeBiMap(Type scriptManagerBridgeType, Type scriptType)
        {
            var field = scriptManagerBridgeType.GetField("_scriptTypeBiMap", BindingFlags.NonPublic | BindingFlags.Static);
            if (field?.GetValue(null) is not object scriptTypeBiMap)
                return false;

            var scriptTypeBiMapType = scriptTypeBiMap.GetType();
            var typeScriptMapField = scriptTypeBiMapType.GetField("_typeScriptMap", BindingFlags.NonPublic | BindingFlags.Instance);
            var scriptTypeMapField = scriptTypeBiMapType.GetField("_scriptTypeMap", BindingFlags.NonPublic | BindingFlags.Instance);
            if (typeScriptMapField?.GetValue(scriptTypeBiMap) is not IDictionary typeScriptMap ||
                scriptTypeMapField?.GetValue(scriptTypeBiMap) is not IDictionary scriptTypeMap)
            {
                return false;
            }

            object? typeKeyToRemove = null;
            IntPtr scriptPtr = IntPtr.Zero;

            foreach (DictionaryEntry entry in typeScriptMap)
            {
                if (entry.Key is Type existingType && existingType == scriptType)
                {
                    typeKeyToRemove = entry.Key;
                    scriptPtr = ExtractIntPtr(entry.Value);
                    break;
                }
            }

            if (typeKeyToRemove == null)
                return false;

            typeScriptMap.Remove(typeKeyToRemove);

            object? scriptKeyToRemove = null;
            foreach (DictionaryEntry entry in scriptTypeMap)
            {
                var keyPtr = ExtractIntPtr(entry.Key);
                if (keyPtr != IntPtr.Zero && keyPtr == scriptPtr)
                {
                    scriptKeyToRemove = entry.Key;
                    break;
                }

                if (entry.Value is Type mappedType && mappedType == scriptType)
                {
                    scriptKeyToRemove = entry.Key;
                    break;
                }
            }

            if (scriptKeyToRemove != null)
                scriptTypeMap.Remove(scriptKeyToRemove);

            return true;
        }

        private static bool EnsurePathTypeMapping(Type scriptManagerBridgeType, Type scriptType, string scriptPath)
        {
            var field = scriptManagerBridgeType.GetField("_pathTypeBiMap", BindingFlags.NonPublic | BindingFlags.Static);
            if (field?.GetValue(null) is not object pathTypeBiMap)
                return false;

            var pathTypeBiMapType = pathTypeBiMap.GetType();
            var addMethod = pathTypeBiMapType.GetMethod("Add", BindingFlags.Public | BindingFlags.Instance);
            var removeMethod = pathTypeBiMapType.GetMethod("RemoveByScriptType", BindingFlags.Public | BindingFlags.Instance);
            var typePathMapField = pathTypeBiMapType.GetField("_typePathMap", BindingFlags.NonPublic | BindingFlags.Instance);
            var pathTypeMapField = pathTypeBiMapType.GetField("_pathTypeMap", BindingFlags.NonPublic | BindingFlags.Instance);

            var typePathMap = typePathMapField?.GetValue(pathTypeBiMap) as IDictionary;
            var pathTypeMap = pathTypeMapField?.GetValue(pathTypeBiMap) as IDictionary;

            removeMethod?.Invoke(pathTypeBiMap, new object[] { scriptType });

            try
            {
                addMethod?.Invoke(pathTypeBiMap, new object[] { scriptPath, scriptType });
            }
            catch (TargetInvocationException tie) when (tie.InnerException is ArgumentException)
            {
                if (typePathMap != null)
                    typePathMap[scriptType] = scriptPath;
                if (pathTypeMap != null)
                    pathTypeMap[scriptPath] = scriptType;
            }

            CleanupStrayEntries(typePathMap, pathTypeMap, scriptType, scriptPath);
            return true;
        }

        private static void CleanupStrayEntries(IDictionary? typePathMap, IDictionary? pathTypeMap, Type scriptType, string scriptPath)
        {
            if (typePathMap != null)
            {
                var strayTypes = new List<object>();
                foreach (DictionaryEntry entry in typePathMap)
                {
                    if (entry.Key is Type otherType && otherType != scriptType &&
                        entry.Value is string path && string.Equals(path, scriptPath, StringComparison.Ordinal))
                    {
                        strayTypes.Add(entry.Key);
                    }
                }

                foreach (var stray in strayTypes)
                    typePathMap.Remove(stray);
            }

            if (pathTypeMap != null)
            {
                var strayPaths = new List<object>();
                foreach (DictionaryEntry entry in pathTypeMap)
                {
                    if (entry.Key is string path && string.Equals(path, scriptPath, StringComparison.Ordinal) &&
                        entry.Value is Type otherType && otherType != scriptType)
                    {
                        strayPaths.Add(entry.Key);
                    }
                }

                foreach (var stray in strayPaths)
                    pathTypeMap.Remove(stray);
            }
        }

        private static bool HasGodotObjectBase(Type type)
        {
            var current = type.BaseType;
            while (current != null && current != typeof(object))
            {
                if (string.Equals(current.FullName, "Godot.GodotObject", StringComparison.Ordinal))
                    return true;
                current = current.BaseType;
            }

            return false;
        }

        private static void RemoveNonGodotShimEntries(Type scriptManagerBridgeType)
        {
            var field = scriptManagerBridgeType.GetField("_pathTypeBiMap", BindingFlags.NonPublic | BindingFlags.Static);
            if (field?.GetValue(null) is not object pathTypeBiMap)
                return;

            var pathTypeBiMapType = pathTypeBiMap.GetType();
            var typePathMapField = pathTypeBiMapType.GetField("_typePathMap", BindingFlags.NonPublic | BindingFlags.Instance);
            var pathTypeMapField = pathTypeBiMapType.GetField("_pathTypeMap", BindingFlags.NonPublic | BindingFlags.Instance);

            var typePathMap = typePathMapField?.GetValue(pathTypeBiMap) as IDictionary;
            var pathTypeMap = pathTypeMapField?.GetValue(pathTypeBiMap) as IDictionary;

            if (typePathMap == null || pathTypeMap == null)
                return;

            var pathsToRemove = new List<object>();
            foreach (DictionaryEntry entry in pathTypeMap)
            {
                if (entry.Key is string path && path.StartsWith(TestShimScriptPathPrefix, StringComparison.Ordinal))
                {
                    pathsToRemove.Add(entry.Key);
                }
            }

            foreach (var path in pathsToRemove)
            {
                if (pathTypeMap[path] is Type type)
                    RemoveFromScriptTypeBiMap(scriptManagerBridgeType, type);

                pathTypeMap.Remove(path);
            }

            var typesToRemove = new List<object>();
            foreach (DictionaryEntry entry in typePathMap)
            {
                if (entry.Key is Type type && !typeof(GodotObject).IsAssignableFrom(type) &&
                    entry.Value is string path && path.StartsWith(TestShimScriptPathPrefix, StringComparison.Ordinal))
                {
                    typesToRemove.Add(entry.Key);
                }
            }

            foreach (var typeKey in typesToRemove)
                typePathMap.Remove(typeKey);
        }

        private static bool IsTestShimType(Type type)
            => type.IsClass && type.FullName != null && type.FullName.EndsWith("_TestsShim", StringComparison.Ordinal) &&
               string.Equals(type.Assembly.GetName().Name, TestShimAssemblyName, StringComparison.OrdinalIgnoreCase);

        private static string? ComputeTestShimScriptPath(string fullTypeName)
        {
            if (string.IsNullOrEmpty(fullTypeName))
                return null;

            var relative = fullTypeName.Replace('.', '/');
            return $"res://fsharp/TestShims/{relative}.cs";
        }

        private static IntPtr ExtractIntPtr(object? value)
        {
            if (value is IntPtr ptr)
                return ptr;

            if (value is nint nativeInt)
                return new IntPtr(nativeInt);

            return IntPtr.Zero;
        }

        private static void EnsureDefaultResolutionDirectories()
        {
            var root = ProjectSettings.GlobalizePath("res://.godot/mono/temp/bin");
            if (!Directory.Exists(root))
                return;

            RegisterResolutionDirectory(root);
            foreach (var directory in Directory.EnumerateDirectories(root))
                RegisterResolutionDirectory(directory);
        }

        private static void RegisterResolutionDirectory(string? directory)
        {
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
                return;

            lock (ResolutionLock)
            {
                if (!ResolutionDirectories.Add(directory))
                    return;

                if (!resolutionHandlerRegistered)
                {
                    AppDomain.CurrentDomain.AssemblyResolve += OnAssemblyResolve;
                    resolutionHandlerRegistered = true;
                }
            }
        }

        private static Assembly? OnAssemblyResolve(object? sender, ResolveEventArgs args)
        {
            var assemblyName = new AssemblyName(args.Name);

            lock (ResolutionLock)
            {
                foreach (var directory in ResolutionDirectories)
                {
                    var candidate = Path.Combine(directory, assemblyName.Name + ".dll");
                    if (!File.Exists(candidate))
                        continue;

                    try
                    {
                        return AssemblyLoadContext.Default.LoadFromAssemblyPath(candidate);
                    }
                    catch
                    {
                        // Ignore and continue searching other directories.
                    }
                }
            }

            return null;
        }
    }

    private static class ScriptManagerBridgeInvoker
    {
        private static readonly Type? BridgeType = Type.GetType("Godot.Bridge.ScriptManagerBridge, GodotSharp");
        private static readonly MethodInfo? LookupMethod =
            BridgeType?.GetMethod("LookupScriptsInAssembly", BindingFlags.NonPublic | BindingFlags.Static);

        public static bool TryLookupScripts(Assembly assembly)
        {
            if (LookupMethod == null)
                return false;

            LookupMethod.Invoke(null, new object[] { assembly });
            return true;
        }
    }
}
