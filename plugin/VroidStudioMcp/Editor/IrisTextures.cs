using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Il2CppInterop.Runtime.InteropTypes;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using static VroidStudioMcp.Interop;
using static VroidStudioMcp.HairMaterials;
using static VroidStudioMcp.RasterLayers;
using Target = VroidStudioMcp.RasterTarget;

namespace VroidStudioMcp;

public static class IrisTextures
{
    private const string Common = "VRoidCore.Editing.Query.AdvancedEdit.GetCommonQuery";
    private const string Begin = "VRoidCore.Editing.History.Command.AdvancedEdit.BeginAdvancedEditCommand";
    private const string TextureVm = "VRoid.Studio.TextureEditor.ViewModel";

    private static Target Resolve(object model)
    {
        var vm = FindType(TextureVm) ?? throw new NotSupportedException("Native texture-editor metadata is unavailable.");
        RuntimeHelpers.RunClassConstructor(vm.TypeHandle);
        var map = vm.GetProperty("s_category2TextureInfo", BindingFlags.Static | BindingFlags.Public)?.GetValue(null)
            ?? throw new NotSupportedException("Native texture category metadata is unavailable.");
        var targets = new List<Target>();
        var diagnostics = new List<string>();
        var groupTypes = NativeStrings(Get(map, "Keys"));
        diagnostics.Add("category count=" + groupTypes.Count);
        foreach (var groupType in groupTypes)
        {
            var category = Call(map, "get_Item", groupType);
            category = NativeAs(category, TextureVm + "+CategoryInfo")
                ?? throw new NotSupportedException("Native texture category info could not be resolved.");
            var infoArray = category.GetType().GetProperty("textureInfos")?.GetValue(category)
                ?? throw new NotSupportedException("Native texture-info array is unavailable for " + groupType);
            var infos = IndexedRead(infoArray, BindingFlags.Public | BindingFlags.Instance)
                ?? throw new NotSupportedException("Native texture-info array cannot be indexed.");
            if (diagnostics.Count < 32) diagnostics.Add(groupType + ":textures=" + infos.Count);
            foreach (var info in infos)
            {
                var irisInfo = NativeAs(info, TextureVm + "+IrisTextureInfo");
                if (irisInfo == null)
                {
                    if (diagnostics.Count < 32) diagnostics.Add(groupType + ":not iris");
                    continue;
                }
                var groups = NativeStrings(Call(model, "GetTransferableGroupIdsOfType", groupType));
                if (diagnostics.Count < 32) diagnostics.Add(groupType + ":IrisTextureInfo/groups=" + groups.Count);
                if (groups.Count != 1) continue;
                var textureKey = Get(irisInfo, "TextureParameterKey");
                var input = New(Common + "+Input", groupType, Get(category, "translationKey"),
                    NativeList(Common + "+Input+IParameterKey"), NativeList(Common + "+Input+IParameterKey"),
                    NativeList(Common + "+Input+TextureKey", textureKey));
                var query = Query("AdvancedEdit.GetCommonQuery", model, NativeList(Common + "+Input", input));
                var images = Sections(query).Select(s => Get(s, "editableImagePath")).Where(p => p != null).ToList();
                if (images.Count != 1) throw new InvalidOperationException("The native iris category did not resolve exactly one image; no changes were made.");
                var transferableId = Get(images[0], "TransferableId") as string;
                var groupId = SafeStr(groups[0]);
                if (string.IsNullOrEmpty(transferableId) || !NativeStrings(Call(model, "GetAllTransferableIdsInTransferableGroup", groupId)).Contains(transferableId))
                    throw new InvalidOperationException("The native iris image does not belong to its resolved transferable group.");
                targets.Add(new Target { Info = irisInfo, Image = images[0], GroupType = groupType, GroupId = groupId, TransferableId = transferableId });
            }
        }
        if (targets.Count != 1) throw new InvalidOperationException($"Expected one native iris target, found {targets.Count}; no changes were made. Native categories: " + string.Join("; ", diagnostics));
        return targets[0];
    }

    private static List<object> Layers(object model, Target target) => RasterLayers.Layers(model, target.Image);

    private static object Layer(object model, Target target, int index)
    {
        var layers = Layers(model, target);
        if (index < 0 || index >= layers.Count) throw new ArgumentException($"layer index {index} is out of range (count {layers.Count}); refresh iris_texture inspect.");
        return RealObj(layers[index]);
    }

    private static object Inspect(object model, Target target)
    {
        var disabled = Call(model, "GetBoolParameter", target.GroupId, Get(Get(target.Info, "OverlayColorDisableKey"), "bodyKey"));
        var left = Call(model, "GetColorParameter", target.GroupId, Get(Get(target.Info, "LeftColorParameterKey"), "bodyKey"));
        var right = Call(model, "GetColorParameter", target.GroupId, Get(Get(target.Info, "RightColorParameterKey"), "bodyKey"));
        object ColorInfo(object value) => value is Color c ? new[] { c.r, c.g, c.b, c.a } : null;
        return new Dictionary<string, object> {
            ["transferable_group_type"] = target.GroupType, ["transferable_group_id"] = target.GroupId,
            ["transferable_id"] = target.TransferableId, ["image_id"] = Get(target.Image, "ImageId"),
            ["prepared"] = Prepared(model, target.Image), ["shared_iris_image"] = true,
            ["overlay_color_enabled"] = disabled is bool b ? !b : null,
            ["left_color_rgba"] = ColorInfo(left), ["right_color_rgba"] = ColorInfo(right),
            ["layers"] = Layers(model, target).Select((p, i) => LayerInfo(model, p, i)).ToArray(),
            ["changed"] = false, ["geometry_changed"] = false
        };
    }

    public static bool TryExecute(string action, int layer, string path, string key, string value, out object result, out string error)
    {
        result = null; error = null;
        try
        {
            var context = Get(VroidState._engineModel, "Context");
            var model = Get(context, "ActiveModel");
            if (!VroidState._inEdit || context == null || model == null) throw new InvalidOperationException("No active native model editing context.");
            var target = Resolve(model);
            bool changed;
            switch (action)
            {
                case "inspect": result = Inspect(model, target); return true;
                case "prepare":
                    changed = !Prepared(model, target.Image);
                    if (changed)
                    {
                        var editable = Call(target.Info, "CreateMakeImageEditable", false);
                        editable = NativeAs(editable, Begin + "+IrisTextureKey") ?? throw new NotSupportedException("Native iris conversion did not return the iris-specific key.");
                        var input = New(Begin + "+OverlayInput", target.TransferableId, target.GroupId, NativeList(Begin + "+IMakeImageEditable", editable));
                        Execute(context, "AdvancedEdit.BeginAdvancedEditCommand", NativeList(Begin + "+Input", input), "Original iris");
                    }
                    break;
                case "import_texture": Import(context, model, target, layer, path); changed = true; break;
                case "export_texture": result = Export(model, target, layer, path); return true;
                case "set_layer": changed = SetLayer(context, model, target, layer, key, value); break;
                default: throw new ArgumentException("action must be inspect, prepare, import_texture, export_texture or set_layer.");
            }
            result = new Dictionary<string, object> { ["action"] = action, ["layer"] = layer, ["changed"] = changed,
                ["native_history"] = true, ["geometry_changed"] = false, ["apply_colors"] = false };
            return true;
        }
        catch (Exception e) { while (e is TargetInvocationException t && t.InnerException != null) e = t.InnerException; error = e.Message; return false; }
    }

    private static void Import(object context, object model, Target target, int layer, string path)
    {
        if (!Prepared(model, target.Image)) throw new InvalidOperationException("Iris texture is asset-backed; run iris_texture prepare first.");
        if (layer < -1) throw new ArgumentException("layer must be -1 to add a layer, or an existing non-negative index.");
        RasterLayers.Import(context, target.Image, layer >= 0 ? Layer(model, target, layer) : null, path);
    }

    private static object Export(object model, Target target, int layer, string path)
        => RasterLayers.Export(model, Layer(model, target, layer), path, "native iris raster layer");

    private static bool SetLayer(object context, object model, Target target, int layer, string key, string value)
        => RasterLayers.SetParameter(context, model, Layer(model, target, layer), key, value, "IrisLayer", false);
}
