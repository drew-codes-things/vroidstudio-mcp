using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Il2CppInterop.Runtime.InteropTypes;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using static VroidStudioMcp.Interop;
using static VroidStudioMcp.HairMaterials;

namespace VroidStudioMcp;

internal sealed class RasterTarget
{
    public object Info, Image;
    public string GroupType, GroupId, TransferableId;
}

internal static class RasterLayers
{
    private const int MaxNativeKeys = 512;

    private const long MaxImportBytes = 64L * 1024 * 1024;
    private const int MaxImportSide = 4096;
    private const long MaxImportPixels = 16777216;
    private const int MaxExportSide = 8192;
    private const int MaxNameLength = 128;
    private const string ParameterCommand = "VRoidCore.Editing.History.Command.ModifyEditableImageLayerTreeParameterSetCommand";
    private static readonly byte[] PngSignature = { 137, 80, 78, 71, 13, 10, 26, 10 };
    private static readonly byte[] IhdrTag = { 0, 0, 0, 13, 73, 72, 68, 82 };

    internal static string ResolvePng(string path, bool mustExist)
    {
        if (string.IsNullOrEmpty(path) || !string.Equals(Path.GetExtension(path), ".png", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("path must end in .png.");
        if (!SafePaths.TryResolve(path, out var resolved, out var error)) throw new ArgumentException(error);
        if (mustExist && !FileOps.IsRegularFile(resolved)) throw new FileNotFoundException("PNG file does not exist.", WinePaths.ToHost(resolved));
        return resolved;
    }

    internal static void Import(object context, object imagePath, object existingLayer, string path)
    {
        var resolved = ResolvePng(path, true);
        if (new FileInfo(resolved).Length > MaxImportBytes) throw new ArgumentException("PNG exceeds the 64 MiB input limit.");
        var bytes = File.ReadAllBytes(resolved);
        if (bytes.Length < 33 || !bytes.Take(8).SequenceEqual(PngSignature) || !bytes.Skip(8).Take(8).SequenceEqual(IhdrTag))
            throw new ArgumentException("Input must contain a PNG signature and IHDR header.");
        int Big(int i) => (bytes[i] << 24) | (bytes[i + 1] << 16) | (bytes[i + 2] << 8) | bytes[i + 3];
        int w = Big(16), h = Big(20);
        if (w <= 0 || h <= 0 || w > MaxImportSide || h > MaxImportSide || (long)w * h > MaxImportPixels)
            throw new ArgumentException("PNG dimensions must be 1..4096 pixels per side (at most 16 megapixels).");
        var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
        try
        {
            if (!ImageConversion.LoadImage(tex, new Il2CppStructArray<byte>(bytes), false)) throw new ArgumentException("Native PNG decoder rejected this file.");
            if (tex.width != w || tex.height != h) throw new ArgumentException("Decoded PNG dimensions do not match its header.");
            var size = New("VRoidCore.Draw.TiledBitmap.BitmapSize", w, h);
            if (existingLayer == null) Execute(context, "LoadImageAsNewRasterLayerCommand", imagePath, size, tex.GetPixels());
            else Execute(context, "LoadImageToEditableImageRasterLayerCommand", existingLayer, size, tex.GetPixels());
        }
        finally { UnityEngine.Object.Destroy(tex); }
    }

    internal static Dictionary<string, object> Export(object model, object layer, string path, string source)
    {
        var resolved = ResolvePng(path, false);
        if (File.Exists(resolved)) throw new ArgumentException("Export destination already exists; choose a new path.");
        var directory = Path.GetDirectoryName(resolved);
        if (!Directory.Exists(directory)) throw new ArgumentException($"Export directory does not exist: {WinePaths.ToHost(directory)}");
        var content = Query("GetRasterLayerContentQuery", model, layer);
        var size = Get(content, "size");
        int w = Convert.ToInt32(Get(size, "x")), h = Convert.ToInt32(Get(size, "y"));
        if (w <= 0 || h <= 0 || w > MaxExportSide || h > MaxExportSide) throw new InvalidOperationException("Native layer exceeds the 8192-pixel export limit.");
        var pixels = Get(content, "rgbaBytes") as Il2CppStructArray<byte> ?? throw new InvalidOperationException("Native layer returned no RGBA pixels.");
        var tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
        try
        {
            tex.LoadRawTextureData(pixels);
            tex.Apply();
            byte[] data = ImageConversion.EncodeToPNG(tex);
            SafePaths.WriteAtomic(resolved, data, false);
            return new Dictionary<string, object> { ["path"] = WinePaths.ToHost(resolved), ["width"] = w, ["height"] = h, ["bytes"] = data.Length, ["changed"] = false, ["source"] = source };
        }
        finally { UnityEngine.Object.Destroy(tex); }
    }

    internal static bool SetParameter(object context, object model, object layer, string key, string value, string label, bool allowBlend, bool allowName = false)
    {
        var parameters = Query("GetEditableImageLayerTreeParameterSetQuery", model, layer);
        string property; object parsed;
        switch (key)
        {
            case "name" when allowName:
                property = "Name";
                if (string.IsNullOrWhiteSpace(value) || value.Length > MaxNameLength || value.Any(char.IsControl))
                    throw new ArgumentException("name must contain 1..128 characters without control characters.");
                parsed = value; break;
            case "visibility":
                property = "Visibility";
                if (!ArgParse.Flag(value, "visibility", out var visible, out var flagError, ("true", true), ("false", false))) throw new ArgumentException(flagError);
                parsed = visible; break;
            case "opacity":
                property = "Opacity";
                if (!ArgParse.Float(value, "opacity", out var opacity, out var floatError, 0, 1)) throw new ArgumentException(floatError);
                parsed = opacity; break;
            case "blend" when allowBlend:
                property = "CompositionMode";
                var nativeType = Get(parameters, property)?.GetType() ?? throw new NotSupportedException("Native layer blend mode is unavailable.");
                if (!Enum.GetNames(nativeType).Contains(value)) throw new ArgumentException("blend must be an exact native name returned by inspect.supported_blends.");
                parsed = Enum.Parse(nativeType, value); break;
            default: throw new ArgumentException(allowBlend ? "set_layer key must be visibility, opacity or blend." : allowName ? "set_layer key must be name, visibility or opacity." : "set_layer key must be visibility or opacity.");
        }
        if (Equals(Get(parameters, property), parsed)) return false;
        var type = FindType(ParameterCommand);
        var ctor = type?.GetConstructors().FirstOrDefault(c => c.GetParameters().Length == 3) ?? throw new NotSupportedException("Native layer command is unavailable.");
        var callback = NativeModifier(ctor.GetParameters()[2].ParameterType, target =>
        {
            if (!Set(target, property, parsed)) throw new InvalidOperationException($"Native layer {property} setter failed.");
        });
        if (Get(context, "IsCommandExecutable") is false) throw new InvalidOperationException("The native model is busy.");
        Call(context, "ExecuteSyncCommand", ctor.Invoke(new[] { $"MCP.{label}.{property}", layer, callback }));
        return true;
    }

    internal static object NativeList(string elementType, params object[] items)
    {
        var element = FindType(elementType) ?? throw new NotSupportedException($"Native type {elementType} is unavailable.");
        var type = typeof(Il2CppSystem.Collections.Generic.List<>).MakeGenericType(element);
        RuntimeHelpers.RunClassConstructor(type.TypeHandle);
        var list = Activator.CreateInstance(type);
        foreach (var item in items) Call(list, "Add", item);
        return list;
    }

    internal static IEnumerable<object> Sections(object parent)
    {
        foreach (var child in EnumerateList(Get(parent, "sections") ?? Get(parent, "childSections")))
        {
            var real = RealObj(child);
            yield return real;
            foreach (var descendant in Sections(real)) yield return descendant;
        }
    }

    internal static List<string> NativeStrings(object source)
    {
        var enumerable = RewrapTo(source, typeof(Il2CppSystem.Collections.Generic.IEnumerable<string>))
            as Il2CppSystem.Collections.Generic.IEnumerable<string>
            ?? throw new NotSupportedException("Native string collection is unavailable.");
        var copy = new Il2CppSystem.Collections.Generic.List<string>(enumerable);
        if (copy.Count > MaxNativeKeys) throw new InvalidOperationException("Native inventory exceeds its bounded limit.");
        var result = new List<string>();
        for (int i = 0; i < copy.Count; i++)
        {
            var key = copy[i];
            if (string.IsNullOrEmpty(key) || result.Contains(key)) throw new InvalidOperationException("Native texture category metadata contains missing or duplicate keys.");
            result.Add(key);
        }
        return result;
    }

    internal static object NativeAs(object source, string typeName)
    {
        if (source is not Il2CppObjectBase) return null;
        var type = FindType(typeName) ?? throw new NotSupportedException($"Native type {typeName} is unavailable.");
        var cast = typeof(Il2CppObjectBase).GetMethods().Single(m => m.Name == "TryCast" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0);
        return cast.MakeGenericMethod(type).Invoke(source, null);
    }

    internal static bool Prepared(object model, object image)
    {
        model = RealObj(model);
        var method = model.GetType().GetMethods().FirstOrDefault(m => m.Name == "TryGetEditableImage" && m.GetParameters().Length == 2 && m.GetParameters()[1].ParameterType.IsByRef)
            ?? throw new NotSupportedException("Native editable-image readiness query is unavailable.");
        var args = new object[] { image, null };
        return method.Invoke(model, args) is true && args[1] != null;
    }

    internal static List<object> Layers(object model, object image)
        => Prepared(model, image) ? EnumerateList(Query("GetEditableImageRasterLayersQuery", model, image)) : new List<object>();

    internal static object LayerInfo(object model, object layer, int index)
    {
        var parameters = Query("GetEditableImageLayerTreeParameterSetQuery", model, layer);
        return new Dictionary<string, object> { ["index"] = index, ["path"] = SafeStr(layer), ["name"] = Get(parameters, "Name"),
            ["visibility"] = Get(parameters, "Visibility"), ["opacity"] = Get(parameters, "Opacity"), ["blend"] = SafeStr(Get(parameters, "CompositionMode")) };
    }
}
