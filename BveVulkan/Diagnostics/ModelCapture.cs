using BveTypes.ClassWrappers;
using ObjectiveHarmonyPatch;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using BveTypes;
using BveVulkan.Graphics.Resources;
using TypeWrapping;

namespace BveVulkan.Diagnostics
{
    public sealed class ModelCapture : IDisposable
    {
        private const string PatchId = "BveVulkan.ModelCapture";

        private readonly MethodInfo _scenarioDraw;
        private readonly MethodInfo _modelDraw;
        private readonly MethodInfo _backgroundDraw;

        private readonly MethodInfo _meshGetter;
        private readonly MethodInfo _materialsGetter;
        private readonly MethodInfo _textureGetter;

        private HarmonyPatch _scenarioPrefix;
        private HarmonyPatch _scenarioPostfix;

        private HarmonyPatch _modelPrefix;
        private HarmonyPatch _modelPostfix;
        private HarmonyPatch _backgroundPrefix;
        private HarmonyPatch _backgroundPostfix;

        private bool _capturing;
        private bool _disposed;

        private int _scenarioDepth;
        private int _backgroundDepth;

        private int _modelDrawCalls;
        private int _nullModelCalls;

        private readonly List<string> _errors =
            new List<string>();

        private readonly Dictionary<object, ModelRecord> _models =
            new Dictionary<object, ModelRecord>(
                ReferenceComparer.Instance
            );

        private readonly Dictionary<object, int> _meshIndices =
            new Dictionary<object, int>(
                ReferenceComparer.Instance
            );

        private readonly Dictionary<int, MeshUploadData> _meshUploadDataByIndex =
            new Dictionary<int, MeshUploadData>();

        private IReadOnlyList<MeshUploadData> _meshUploadSnapshot =
            Array.Empty<MeshUploadData>();

        private int _meshSetVersion;
        private long _frameId;

        private readonly List<MeshDrawCall> _frameDrawCalls =
            new List<MeshDrawCall>();

        private readonly Dictionary<int, ModelRenderData> _frameModels =
            new Dictionary<int, ModelRenderData>();

        internal FrameSnapshot LatestFrame { get; private set; }

        public bool CaptureEnabled { get; set; }

        public bool SuppressOriginalModelDraw { get; set; }

        private D3DTransformReader _transformReader;

        private static readonly string MaterialDiagnosticPath =
            Path.Combine(
                Path.GetTempPath(),
                "BveVulkan-material-diagnostics.txt");

        private static readonly string DeviceMaterialDiagnosticPath =
            Path.Combine(
                Path.GetTempPath(),
                "BveVulkan-device-material-diagnostics.txt");

        private object _d3dDevice;

        // Temporary probe: allow BVE's original Model.Draw to execute into
        // its hidden D3D9 backbuffer so we can read the actual device material.
        // The native Present hook still presents only the Vulkan frame.
        public bool ProbeD3DMaterialState { get; set; } = true;

        public ModelCapture(BveTypeSet bveTypes)
        {
            if (bveTypes == null)
                throw new ArgumentNullException(nameof(bveTypes));

            try
            {
                File.WriteAllText(
                    MaterialDiagnosticPath,
                    "BveVulkan material diagnostics\r\n" +
                    "Values are captured once per Model object.\r\n\r\n",
                    Encoding.UTF8);

                File.WriteAllText(
                    DeviceMaterialDiagnosticPath,
                    "BveVulkan D3D9 device material probe\r\n" +
                    "BVE Model.Draw is temporarily allowed to execute into the D3D9 backbuffer;\r\n" +
                    "the native Present hook should continue to present only the Vulkan frame.\r\n\r\n",
                    Encoding.UTF8);
            }
            catch
            {
            }

            // Resolve BVE methods.
            _scenarioDraw = (MethodInfo)
                bveTypes.GetClassInfoOf<Scenario>()
                    .GetSourceMethodOf(nameof(Scenario.Draw))
                    .Source;

            ClassMemberSet modelMembers =
                bveTypes.GetClassInfoOf<Model>();

            _modelDraw = (MethodInfo)
                modelMembers
                    .GetSourceMethodOf(nameof(Model.Draw))
                    .Source;

            _backgroundDraw = (MethodInfo)
                bveTypes.GetClassInfoOf<Background>()
                    .GetSourceMethodOf(nameof(Background.Draw))
                    .Source;

            // Resolve model data getters.
            _meshGetter = (MethodInfo)
                modelMembers
                    .GetSourcePropertyGetterOf("Mesh")
                    .Source;

            _materialsGetter = (MethodInfo)
                modelMembers
                    .GetSourcePropertyGetterOf(nameof(Model.Materials))
                    .Source;

            _textureGetter = (MethodInfo)
                bveTypes.GetClassInfoOf<MaterialInfo>()
                    .GetSourcePropertyGetterOf("Texture")
                    .Source;

            // Permanent scene boundary hooks.
            _scenarioPrefix = HarmonyPatch.Patch(
                PatchId,
                _scenarioDraw,
                PatchType.Prefix
            );

            _scenarioPrefix.Invoked += OnScenarioDrawing;

            _scenarioPostfix = HarmonyPatch.Patch(
                PatchId,
                _scenarioDraw,
                PatchType.Postfix
            );

            _scenarioPostfix.Invoked += OnScenarioDrawn;

            // Draw hooks stay installed for the plugin lifetime.
            _modelPrefix = HarmonyPatch.Patch(
                PatchId,
                _modelDraw,
                PatchType.Prefix);
            _modelPrefix.Invoked += OnModelDrawing;

            _modelPostfix = HarmonyPatch.Patch(
                PatchId,
                _modelDraw,
                PatchType.Postfix);
            _modelPostfix.Invoked += OnModelDrawn;

            _backgroundPrefix = HarmonyPatch.Patch(
                PatchId,
                _backgroundDraw,
                PatchType.Prefix);
            _backgroundPrefix.Invoked += OnBackgroundDrawing;

            _backgroundPostfix = HarmonyPatch.Patch(
                PatchId,
                _backgroundDraw,
                PatchType.Postfix);
            _backgroundPostfix.Invoked += OnBackgroundDrawn;
        }

        // =========================================================
        // Public API
        // =========================================================

        public long FrameId => _frameId;

        // =========================================================
        // Scenario hooks
        // =========================================================

        private PatchInvokationResult OnScenarioDrawing(
            object sender,
            PatchInvokedEventArgs e)
        {
            if (_disposed || !CaptureEnabled)
                return PatchInvokationResult.DoNothing(e);

            if (_scenarioDepth == 0)
                BeginFrame();

            _scenarioDepth++;
            _capturing = true;

            return PatchInvokationResult.DoNothing(e);
        }

        private PatchInvokationResult OnScenarioDrawn(
            object sender,
            PatchInvokedEventArgs e)
        {
            if (_scenarioDepth > 0)
            {
                _scenarioDepth--;

                if (_scenarioDepth == 0)
                {
                    _capturing = false;
                    FinishFrame();
                }
            }

            return PatchInvokationResult.DoNothing(e);
        }

        // =========================================================
        // Per-frame capture lifecycle
        // =========================================================

        private void BeginFrame()
        {
            _backgroundDepth = 0;

            _modelDrawCalls = 0;
            _frameDrawCalls.Clear();
            _frameModels.Clear();
            _nullModelCalls = 0;
            _errors.Clear();

            // The D3D9 device may not exist when the plugin is constructed.
            // Resolve it lazily at the first Scenario.Draw.
            if (_transformReader == null)
            {
                try
                {
                    _transformReader = new D3DTransformReader();
                }
                catch
                {
                    _transformReader = null;
                }
            }
        }

        private void FinishFrame()
        {
            List<ModelRenderData> models =
                new List<ModelRenderData>(_frameModels.Values);

            models.Sort(
                (a, b) => a.ModelIndex.CompareTo(b.ModelIndex));

            LatestFrame = new FrameSnapshot(
                ++_frameId,
                _meshSetVersion,
                _meshUploadSnapshot,
                _frameDrawCalls.ToArray(),
                models.ToArray());
        }

        private void StopFrameHooks()
        {
            _modelPrefix?.Dispose();
            _modelPrefix = null;

            _modelPostfix?.Dispose();
            _modelPostfix = null;

            _backgroundPrefix?.Dispose();
            _backgroundPrefix = null;

            _backgroundPostfix?.Dispose();
            _backgroundPostfix = null;
        }

        // =========================================================
        // Background exclusion
        // =========================================================

        private PatchInvokationResult OnBackgroundDrawing(
            object sender,
            PatchInvokedEventArgs e)
        {
            if (_capturing)
            {
                _backgroundDepth++;
            }

            return PatchInvokationResult.DoNothing(e);
        }

        private PatchInvokationResult OnBackgroundDrawn(
            object sender,
            PatchInvokedEventArgs e)
        {
            if (_capturing && _backgroundDepth > 0)
                _backgroundDepth--;

            return PatchInvokationResult.DoNothing(e);
        }

        // =========================================================
        // Model capture
        // =========================================================

        private PatchInvokationResult OnModelDrawing(
            object sender,
            PatchInvokedEventArgs e)
        {
            if (!_capturing || _scenarioDepth <= 0 || _backgroundDepth > 0)
                return PatchInvokationResult.DoNothing(e);

            _modelDrawCalls++;

            object source = e.Instance;

            if (source == null)
            {
                _nullModelCalls++;
                return GetModelDrawResult(e);
            }

            try
            {
                if (!_models.TryGetValue(source, out ModelRecord record))
                {
                    record = InspectModel(source);
                    record.Index = _models.Count;
                    _models.Add(source, record);
                }

                if (!record.DeviceMaterialProbeStarted)
                {
                    record.DeviceMaterialProbeStarted = true;
                    record.DeviceMaterialBeforeDraw =
                        ReadCurrentD3D9DeviceMaterial();
                }

                bool skipZWrite =
                    e.Args != null &&
                    e.Args.Length >= 2 &&
                    e.Args[1] is bool value &&
                    value;

                EnsureMeshCaptured(record);

                if (record.MeshIndex < 0)
                    return GetModelDrawResult(e);

                if (record.RenderData == null)
                    record.RenderData = BuildModelRenderData(record);

                if (!record.MaterialDiagnosticWritten)
                {
                    WriteMaterialDiagnostics(record);
                    record.MaterialDiagnosticWritten = true;
                }

                _frameModels[record.Index] = record.RenderData;

                try
                {
                    TransformSnapshot transform =
                        _transformReader.Capture();

                    _frameDrawCalls.Add(
                        new MeshDrawCall(
                            _modelDrawCalls,
                            record.Index,
                            record.MeshIndex,
                            skipZWrite,
                            transform.World,
                            transform.View,
                            transform.Projection));
                }
                catch
                {
                    // Skip only this DrawCall if its transform is unavailable.
                }
            }
            catch
            {
                // Skip only this model if its source data cannot be read.
            }

            return GetModelDrawResult(e);
        }

        private PatchInvokationResult OnModelDrawn(
            object sender,
            PatchInvokedEventArgs e)
        {
            if (_capturing && e.Instance != null &&
                _models.TryGetValue(e.Instance, out ModelRecord record) &&
                !record.DeviceMaterialProbeWritten)
            {
                string after = ReadCurrentD3D9DeviceMaterial();

                try
                {
                    StringBuilder sb = new StringBuilder();
                    sb.AppendLine("============================================================");
                    sb.AppendLine("ModelIndex: " + record.Index);
                    sb.AppendLine("RuntimeType: " + record.RuntimeType);
                    sb.AppendLine("MeshIndex: " + record.MeshIndex);
                    sb.AppendLine("MaterialCount: " + record.MaterialCount);
                    sb.AppendLine("AttributeRangeCount: " + record.AttributeRanges.Count);
                    sb.AppendLine("Before Model.Draw: " +
                        (record.DeviceMaterialBeforeDraw ?? "<not captured>"));
                    sb.AppendLine("After Model.Draw:  " + after);

                    File.AppendAllText(
                        DeviceMaterialDiagnosticPath,
                        sb.ToString(),
                        Encoding.UTF8);
                }
                catch
                {
                }

                record.DeviceMaterialProbeWritten = true;
            }

            return PatchInvokationResult.DoNothing(e);
        }

        private PatchInvokationResult GetModelDrawResult(
            PatchInvokedEventArgs e)
        {
            // During this diagnostic pass, keep BVE's original Model.Draw
            // running so Device.Material reflects the material it actually
            // uses. Direct3D9 Present remains suppressed by Main's native hook.
            if (ProbeD3DMaterialState && _capturing)
                return PatchInvokationResult.DoNothing(e);

            return SuppressOriginalModelDraw
                ? new PatchInvokationResult(SkipModes.SkipOriginal)
                : PatchInvokationResult.DoNothing(e);
        }

        private string ReadCurrentD3D9DeviceMaterial()
        {
            try
            {
                if (_d3dDevice == null)
                {
                    object provider = ReadStaticMember(
                        typeof(Direct3DProvider),
                        "Instance");

                    if (provider == null)
                        return "<Direct3DProvider.Instance is null>";

                    _d3dDevice = ReadMember(provider, "Device");
                }

                if (_d3dDevice == null)
                    return "<Direct3DProvider.Device is null>";

                object material = ReadMember(_d3dDevice, "Material");
                if (material == null)
                    return "<Device.Material unavailable>";

                object diffuse = ReadMember(material, "Diffuse");
                if (diffuse == null)
                    return "<Material.Diffuse unavailable>; MaterialType=" +
                           material.GetType().FullName;

                MaterialColor4 color = ReadMaterialColor(diffuse);
                return "Diffuse=" + FormatColor(color) +
                       "; MaterialType=" + material.GetType().FullName +
                       "; DiffuseRaw=" + DescribeColorObject(diffuse);
            }
            catch (Exception ex)
            {
                return "<error: " + ex.GetType().FullName + ": " +
                       ex.Message + ">";
            }
        }

        private void EnsureMeshCaptured(ModelRecord record)
        {
            if (record.MeshSource == null)
            {
                record.MeshCaptureAttempted = true;
                record.MeshIndex = -1;
                return;
            }

            if (record.MeshIndex >= 0)
                return;

            if (_meshIndices.TryGetValue(
                    record.MeshSource,
                    out int existingMeshIndex))
            {
                record.MeshIndex = existingMeshIndex;
                return;
            }

            if (record.MeshCaptureAttempted)
                return;

            // A mesh is read from the D3D9 buffers only once. The resulting
            // byte arrays remain cached in memory and are uploaded by Vulkan.
            record.MeshCaptureAttempted = true;

            int meshIndex = _meshUploadDataByIndex.Count;

            MeshUploadData uploadData =
                MeshDataExporter.CaptureMesh(
                    record.MeshSource,
                    meshIndex);

            _meshIndices.Add(record.MeshSource, meshIndex);
            _meshUploadDataByIndex.Add(meshIndex, uploadData);

            record.MeshIndex = meshIndex;

            _meshSetVersion++;

            List<MeshUploadData> allMeshes =
                new List<MeshUploadData>(_meshUploadDataByIndex.Values);
            allMeshes.Sort(
                (a, b) => a.MeshId.CompareTo(b.MeshId));
            _meshUploadSnapshot = allMeshes.ToArray();
        }

        // =========================================================
        // Model inspection
        // =========================================================

        private ModelRecord InspectModel(object source)
        {
            ModelRecord record = new ModelRecord
            {
                RuntimeType = source.GetType().FullName
            };

            // Get the original D3D9 Mesh object.
            object mesh = _meshGetter.Invoke(source, null);

            record.MeshSource = mesh;

            if (mesh == null)
            {
                record.MeshType = "<null>";
            }
            else
            {
                record.MeshType = mesh.GetType().FullName;

                record.VertexCount =
                    ReadInteger(mesh, "VertexCount");

                record.FaceCount =
                    ReadInteger(mesh, "FaceCount");

                record.BytesPerVertex =
                    ReadInteger(mesh, "BytesPerVertex");
                
                CaptureAttributeTable(mesh, record);
                
                CaptureMeshMaterialColors(mesh, record);
            }

            // Read the original material array.
            object rawMaterials =
                _materialsGetter.Invoke(source, null);

            Array materials = rawMaterials as Array;

            if (materials != null)
            {
                record.MaterialCount = materials.Length;

                for (int i = 0; i < materials.Length; i++)
                {
                    object material = materials.GetValue(i);

                    string description = DescribeMaterial(
                        i,
                        material,
                        out IntPtr texturePointer);

                    record.MaterialDescriptions.Add(description);

                    record.MaterialTexturePointers[i] =
                        texturePointer;

                    record.MaterialDiagnosticLines.Add(
                        $"Model.Materials[{i}] type=" +
                        (material == null ? "<null>" : material.GetType().FullName) +
                        $", TexturePointer=0x{texturePointer.ToInt64():X}");

                    // Prefer the diffuse color owned by BVE's Model.Materials.
                    // Mesh.GetMaterials() remains available as a fallback.
                    CaptureModelMaterialColor(i, material, record);
                }
            }
            else
            {
                record.MaterialCount = -1;
            }

            return record;
        }

        
        private string DescribeMaterial(
            int index,
            object material,
            out IntPtr texturePointer)
        {
            texturePointer = IntPtr.Zero;

            if (material == null)
                return $"  Material[{index}]: null";

            StringBuilder sb = new StringBuilder();

            sb.AppendLine(
                $"  Material[{index}]: {material.GetType().FullName}"
            );

            object texture =
                _textureGetter.Invoke(material, null);

            if (texture == null)
            {
                sb.AppendLine("    Texture: <null>");
            }
            else
            {
                sb.AppendLine(
                    "    Texture: " +
                    texture.GetType().FullName
                );

                try
                {
                    D3D9TextureImage image =
                        D3D9TextureCache.GetOrRead(texture);

                    texturePointer = image.SourcePointer;

                    sb.AppendLine(
                        $"    Texture Size: {image.Width}x{image.Height}"
                    );

                    sb.AppendLine(
                        $"    Texture Format: {image.SourceFormat}"
                    );

                    sb.AppendLine(
                        $"    Texture Memory: {image.Rgba8.Length:N0} bytes"
                    );
                }
                catch (Exception ex)
                {
                    sb.AppendLine(
                        "    Texture Readback Failed: " +
                        ex.GetType().Name + ": " + ex.Message
                    );
                }
            }

            sb.AppendLine(
                "    Is2D: " + ReadMemberText(material, "Is2D")
            );

            sb.AppendLine(
                "    Diffuse: " + ReadMemberText(material, "Diffuse")
            );

            sb.AppendLine(
                "    Ambient: " + ReadMemberText(material, "Ambient")
            );

            sb.AppendLine(
                "    Specular: " + ReadMemberText(material, "Specular")
            );

            sb.AppendLine(
                "    Emissive: " + ReadMemberText(material, "Emissive")
            );

            return sb.ToString();
        }

        private void CaptureAttributeTable(
    object mesh,
    ModelRecord record)
{
    try
    {
        object rawTable = InvokeNoArgument(
            mesh,
            "GetAttributeTable");

        Array table = rawTable as Array;

        if (table == null)
            throw new InvalidDataException(
                "GetAttributeTable returned an invalid result.");

        foreach (object entry in table)
        {
            if (entry == null)
                throw new InvalidDataException(
                    "Attribute Table contains a null entry.");

            AttributeRangeRecord range =
                new AttributeRangeRecord
                {
                    AttributeId = ReadUIntMember(entry, "AttribId"),
                    FaceStart = ReadUIntMember(entry, "FaceStart"),
                    FaceCount = ReadUIntMember(entry, "FaceCount"),
                    VertexStart = ReadUIntMember(entry, "VertexStart"),
                    VertexCount = ReadUIntMember(entry, "VertexCount")
                };

            ulong faceEnd =
                (ulong)range.FaceStart + range.FaceCount;

            if (record.FaceCount.HasValue &&
                faceEnd > (ulong)record.FaceCount.Value)
            {
                throw new InvalidDataException(
                    $"Attribute {range.AttributeId} exceeds Mesh face range.");
            }

            record.AttributeRanges.Add(range);
        }
    }
    catch (Exception ex)
    {
        record.AttributeRanges.Clear();
        record.AttributeTableError = ex.ToString();

        if (_errors.Count < 32)
        {
            _errors.Add(
                $"Attribute Table read failed: {ex}");
        }
    }
}
        
        private void CaptureModelMaterialColor(
            int materialIndex,
            object material,
            ModelRecord record)
        {
            try
            {
                object diffuse = ReadMember(material, "Diffuse");
                record.MaterialDiagnosticLines.Add(
                    $"  Model.Materials[{materialIndex}].Diffuse: " +
                    DescribeColorObject(diffuse));

                if (diffuse == null)
                    return;

                MaterialColor4 parsed = ReadMaterialColor(diffuse);
                record.ModelMaterialDiffuseColors[materialIndex] = parsed;
                record.MaterialDiagnosticLines.Add(
                    "  Model.Materials parsed RGBA=" + FormatColor(parsed));
            }
            catch (Exception ex)
            {
                if (_errors.Count < 32)
                {
                    _errors.Add(
                        $"Model Material[{materialIndex}] Diffuse read failed: {ex}");
                }
            }
        }

        private void CaptureMeshMaterialColors(
            object mesh,
            ModelRecord record)
        {
            try
            {
                object rawMaterials =
                    InvokeNoArgument(mesh, "GetMaterials");

                Array materials = rawMaterials as Array;

                if (materials == null)
                    throw new InvalidDataException(
                        "GetMaterials returned an invalid result.");

                record.MaterialDiagnosticLines.Add(
                    $"Mesh.GetMaterials count={materials.Length}");

                for (int i = 0; i < materials.Length; i++)
                {
                    object extendedMaterial = materials.GetValue(i);

                    if (extendedMaterial == null)
                    {
                        record.MaterialDiagnosticLines.Add(
                            $"  Mesh.GetMaterials[{i}]=<null>");
                        continue;
                    }

                    object materialD3D =
                        ReadMember(extendedMaterial, "MaterialD3D");

                    if (materialD3D == null)
                    {
                        record.MaterialDiagnosticLines.Add(
                            $"  Mesh.GetMaterials[{i}] type={extendedMaterial.GetType().FullName}, MaterialD3D=<null>");
                        continue;
                    }

                    object diffuse =
                        ReadMember(materialD3D, "Diffuse");

                    record.MaterialDiagnosticLines.Add(
                        $"  Mesh.GetMaterials[{i}] type={extendedMaterial.GetType().FullName}, " +
                        $"MaterialD3D={materialD3D.GetType().FullName}, Diffuse: " +
                        DescribeColorObject(diffuse));

                    if (diffuse == null)
                        continue;

                    MaterialColor4 color = ReadMaterialColor(diffuse);
                    record.MaterialDiffuseColors[i] = color;
                    record.MaterialDiagnosticLines.Add(
                        "  Mesh.GetMaterials parsed RGBA=" + FormatColor(color));
                }
            }
            catch (Exception ex)
            {
                record.MaterialDiagnosticLines.Add(
                    "Mesh.GetMaterials ERROR: " + ex);

                if (_errors.Count < 32)
                {
                    _errors.Add(
                        $"Mesh Material read failed: {ex}");
                }
            }
        }

        private static string DescribeColorObject(object color)
        {
            if (color == null)
                return "<null>";

            return color.GetType().FullName +
                   " { Red=" + ReadMemberText(color, "Red") +
                   ", Green=" + ReadMemberText(color, "Green") +
                   ", Blue=" + ReadMemberText(color, "Blue") +
                   ", Alpha=" + ReadMemberText(color, "Alpha") +
                   ", R=" + ReadMemberText(color, "R") +
                   ", G=" + ReadMemberText(color, "G") +
                   ", B=" + ReadMemberText(color, "B") +
                   ", A=" + ReadMemberText(color, "A") +
                   ", X=" + ReadMemberText(color, "X") +
                   ", Y=" + ReadMemberText(color, "Y") +
                   ", Z=" + ReadMemberText(color, "Z") +
                   ", W=" + ReadMemberText(color, "W") + " }";
        }

        private static string FormatColor(MaterialColor4 color)
        {
            return string.Format(
                CultureInfo.InvariantCulture,
                "({0:R}, {1:R}, {2:R}, {3:R})",
                color.R, color.G, color.B, color.A);
        }

        private static MaterialColor4 ReadMaterialColor(object color)
        {
            if (color == null)
                throw new InvalidDataException(
                    "Material Diffuse color is null.");

            return new MaterialColor4(
                ReadColorComponent(color, "Red", "R", "X"),
                ReadColorComponent(color, "Green", "G", "Y"),
                ReadColorComponent(color, "Blue", "B", "Z"),
                ReadColorComponent(color, "Alpha", "A", "W")
            );
        }

        private static float ReadColorComponent(
            object color,
            params string[] names)
        {
            foreach (string name in names)
            {
                object value = ReadMember(color, name);

                if (value != null)
                {
                    return Convert.ToSingle(
                        value,
                        CultureInfo.InvariantCulture);
                }
            }

            throw new MissingMemberException(
                color.GetType().FullName,
                string.Join("/", names));
        }

private static object InvokeNoArgument(
    object target,
    string methodName)
{
    const BindingFlags flags =
        BindingFlags.Instance |
        BindingFlags.Public |
        BindingFlags.NonPublic;

    for (Type type = target.GetType();
         type != null;
         type = type.BaseType)
    {
        foreach (MethodInfo method in type.GetMethods(flags))
        {
            if (method.Name == methodName &&
                method.GetParameters().Length == 0)
            {
                return method.Invoke(target, null);
            }
        }
    }

    throw new MissingMethodException(
        target.GetType().FullName,
        methodName);
}

private static uint ReadUIntMember(
    object target,
    string name)
{
    object value = ReadMember(target, name);

    if (value == null)
        throw new MissingMemberException(
            target.GetType().FullName,
            name);

    return Convert.ToUInt32(
        value,
        CultureInfo.InvariantCulture);
}
        
        // =========================================================
        // Reflection helpers
        // =========================================================

        private static object ReadStaticMember(Type type, string name)
        {
            const BindingFlags flags =
                BindingFlags.Static |
                BindingFlags.Public |
                BindingFlags.NonPublic |
                BindingFlags.FlattenHierarchy;

            PropertyInfo property = type.GetProperty(name, flags);
            if (property != null &&
                property.CanRead &&
                property.GetIndexParameters().Length == 0)
            {
                return property.GetValue(null, null);
            }

            FieldInfo field = type.GetField(name, flags);
            if (field != null)
                return field.GetValue(null);

            throw new MissingMemberException(type.FullName, name);
        }

        private static object ReadMember(object target, string name)
        {
            if (target == null)
                return null;

            const BindingFlags flags =
                BindingFlags.Instance |
                BindingFlags.Public |
                BindingFlags.NonPublic |
                BindingFlags.DeclaredOnly;

            for (Type type = target.GetType();
                 type != null;
                 type = type.BaseType)
            {
                PropertyInfo property =
                    type.GetProperty(name, flags);

                if (property != null &&
                    property.CanRead &&
                    property.GetIndexParameters().Length == 0)
                {
                    try
                    {
                        return property.GetValue(target, null);
                    }
                    catch
                    {
                        // Try a field with the same name.
                    }
                }

                FieldInfo field = type.GetField(name, flags);

                if (field != null)
                {
                    try
                    {
                        return field.GetValue(target);
                    }
                    catch
                    {
                    }
                }
            }

            return null;
        }

        private static long? ReadInteger(
            object target,
            string name)
        {
            object value = ReadMember(target, name);

            if (value == null)
                return null;

            try
            {
                return Convert.ToInt64(
                    value,
                    CultureInfo.InvariantCulture
                );
            }
            catch
            {
                return null;
            }
        }

        private static string ReadMemberText(
            object target,
            string name)
        {
            object value = ReadMember(target, name);

            if (value == null)
                return "<unavailable>";

            try
            {
                return Convert.ToString(
                    value,
                    CultureInfo.InvariantCulture
                );
            }
            catch
            {
                return $"<{value.GetType().FullName}>";
            }
        }

        
        private static void WriteMaterialDiagnostics(ModelRecord model)
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("============================================================");
                sb.AppendLine($"ModelIndex: {model.Index}");
                sb.AppendLine($"RuntimeType: {model.RuntimeType}");
                sb.AppendLine($"MeshType: {model.MeshType}");
                sb.AppendLine($"MeshIndex: {model.MeshIndex}");
                sb.AppendLine($"BytesPerVertex: {model.BytesPerVertex}");
                sb.AppendLine($"MaterialCount (Model.Materials): {model.MaterialCount}");
                sb.AppendLine($"AttributeRangeCount: {model.AttributeRanges.Count}");

                foreach (string line in model.MaterialDiagnosticLines)
                    sb.AppendLine(line);

                sb.AppendLine("Mesh.GetMaterials parsed colors:");
                foreach (KeyValuePair<int, MaterialColor4> pair in model.MaterialDiffuseColors)
                    sb.AppendLine($"  [{pair.Key}] {FormatColor(pair.Value)}");

                sb.AppendLine("Model.Materials parsed colors:");
                foreach (KeyValuePair<int, MaterialColor4> pair in model.ModelMaterialDiffuseColors)
                    sb.AppendLine($"  [{pair.Key}] {FormatColor(pair.Value)}");

                sb.AppendLine("Final Vulkan subsets:");
                if (model.RenderData != null)
                {
                    foreach (MeshSubsetData subset in model.RenderData.Subsets)
                    {
                        sb.AppendLine(
                            string.Format(
                                CultureInfo.InvariantCulture,
                                "  Attr={0}, FaceStart={1}, FaceCount={2}, Texture=0x{3:X}, Diffuse={4}",
                                subset.AttributeId,
                                subset.FaceStart,
                                subset.FaceCount,
                                subset.TexturePointer.ToInt64(),
                                FormatColor(subset.DiffuseColor)));
                    }
                }

                File.AppendAllText(
                    MaterialDiagnosticPath,
                    sb.ToString(),
                    Encoding.UTF8);
            }
            catch
            {
            }
        }

        private ModelRenderData BuildModelRenderData(ModelRecord model)
        {
            if (model == null || model.MeshIndex < 0)
                return null;

            List<MeshSubsetData> subsets =
                new List<MeshSubsetData>(model.AttributeRanges.Count);

            foreach (AttributeRangeRecord range in model.AttributeRanges)
            {
                IntPtr texturePointer = IntPtr.Zero;
                MaterialColor4 diffuseColor = MaterialColor4.White;

                if (range.AttributeId <= int.MaxValue)
                {
                    int materialIndex = (int)range.AttributeId;

                    model.MaterialTexturePointers.TryGetValue(
                        materialIndex,
                        out texturePointer);

                    if (model.MaterialDiffuseColors.TryGetValue(
                            materialIndex,
                            out MaterialColor4 meshMaterialColor))
                    {
                        // DirectX .x material data is retained by Mesh.GetMaterials().
                        diffuseColor = meshMaterialColor;
                    }
                    else if (model.ModelMaterialDiffuseColors.TryGetValue(
                                 materialIndex,
                                 out MaterialColor4 modelMaterialColor))
                    {
                        // BVE MaterialInfo is only a fallback; it may contain defaults.
                        diffuseColor = modelMaterialColor;
                    }
                }

                subsets.Add(
                    new MeshSubsetData(
                        range.AttributeId,
                        range.FaceStart,
                        range.FaceCount,
                        range.VertexStart,
                        range.VertexCount,
                        texturePointer,
                        diffuseColor));
            }

            return new ModelRenderData(
                model.Index,
                model.MeshIndex,
                subsets);
        }

        // =========================================================
        // Disposal
        // =========================================================

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;

            _meshIndices.Clear();
            _capturing = false;

            StopFrameHooks();

            _scenarioPrefix?.Dispose();
            _scenarioPrefix = null;

            _scenarioPostfix?.Dispose();
            _scenarioPostfix = null;

            _models.Clear();

            _transformReader = null;
            _frameDrawCalls.Clear();
            _frameModels.Clear();
            _meshIndices.Clear();
            _meshUploadDataByIndex.Clear();
            _meshUploadSnapshot = Array.Empty<MeshUploadData>();
            LatestFrame = null;
        }

        // Reference identity comparer.
        private sealed class ReferenceComparer :
            IEqualityComparer<object>
        {
            public static readonly ReferenceComparer Instance =
                new ReferenceComparer();

            public new bool Equals(object x, object y)
            {
                return ReferenceEquals(x, y);
            }

            public int GetHashCode(object obj)
            {
                return RuntimeHelpers.GetHashCode(obj);
            }
        }

        private sealed class ModelRecord
        {
            public int Index;
            public string RuntimeType;
            public string MeshType;
            public object MeshSource;
            public long? VertexCount;
            public long? FaceCount;
            public long? BytesPerVertex;
            public int MaterialCount;

            public readonly List<string> MaterialDescriptions =
                new List<string>();

            public int MeshIndex = -1;
            public bool MeshCaptureAttempted;
            public ModelRenderData RenderData;
            public bool MaterialDiagnosticWritten;
            public bool DeviceMaterialProbeStarted;
            public bool DeviceMaterialProbeWritten;
            public string DeviceMaterialBeforeDraw;
            public readonly List<string> MaterialDiagnosticLines =
                new List<string>();
            
            public readonly List<AttributeRangeRecord> AttributeRanges =
                new List<AttributeRangeRecord>();

            public readonly Dictionary<int, IntPtr> MaterialTexturePointers =
                new Dictionary<int, IntPtr>();
            
            // Mesh.GetMaterials() values from the original D3D9 mesh.
            public readonly Dictionary<int, MaterialColor4> MaterialDiffuseColors =
                new Dictionary<int, MaterialColor4>();

            // BVE Model.Materials[i].Diffuse values, used only as fallback.
            public readonly Dictionary<int, MaterialColor4> ModelMaterialDiffuseColors =
                new Dictionary<int, MaterialColor4>();

            public string AttributeTableError;
        }
        
        private sealed class AttributeRangeRecord
        {
            public uint AttributeId;
            public uint FaceStart;
            public uint FaceCount;
            public uint VertexStart;
            public uint VertexCount;
        }
    }

    internal sealed class FrameSnapshot
    {
        public long FrameId { get; }
        public int MeshSetVersion { get; }
        public IReadOnlyList<MeshUploadData> AllMeshes { get; }
        public IReadOnlyList<MeshDrawCall> DrawCalls { get; }
        public IReadOnlyList<ModelRenderData> Models { get; }

        public FrameSnapshot(
            long frameId,
            int meshSetVersion,
            IReadOnlyList<MeshUploadData> allMeshes,
            IReadOnlyList<MeshDrawCall> drawCalls,
            IReadOnlyList<ModelRenderData> models)
        {
            FrameId = frameId;
            MeshSetVersion = meshSetVersion;
            AllMeshes = allMeshes ?? Array.Empty<MeshUploadData>();
            DrawCalls = drawCalls ?? Array.Empty<MeshDrawCall>();
            Models = models ?? Array.Empty<ModelRenderData>();
        }
    }

}