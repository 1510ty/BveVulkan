using BveEx.PluginHost.Plugins;
using BveEx.PluginHost.Plugins.Extensions;
using BveTypes.ClassWrappers;
using BveVulkan.Graphics;
using ObjectiveHarmonyPatch;
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using BveVulkan.Diagnostics;
using TypeWrapping;

namespace BveVulkan
{
    [Plugin(PluginType.Extension)]
    public class Main : AssemblyPluginBase, IExtension
    {
        private const int DevicePresentVTableIndex = 17;
        private const int DeviceExPresentVTableIndex = 121;
        private const int SwapChainPresentVTableIndex = 3;
        private const int SwapChainGetDeviceVTableIndex = 8;
        private const int UnknownReleaseVTableIndex = 2;
        private const uint PageExecuteReadWrite = 0x40;
        private const int HResultOk = 0;
        private const int HResultFail = unchecked((int)0x80004005);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int DevicePresentNative(
            IntPtr self,
            IntPtr sourceRect,
            IntPtr destinationRect,
            IntPtr windowOverride,
            IntPtr dirtyRegion);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int DevicePresentExNative(
            IntPtr self,
            IntPtr sourceRect,
            IntPtr destinationRect,
            IntPtr windowOverride,
            IntPtr dirtyRegion,
            uint flags);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int SwapChainPresentNative(
            IntPtr self,
            IntPtr sourceRect,
            IntPtr destinationRect,
            IntPtr windowOverride,
            IntPtr dirtyRegion,
            uint flags);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int SwapChainGetDeviceNative(
            IntPtr self,
            out IntPtr device);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate uint ComReleaseNative(IntPtr self);

        private static readonly DevicePresentNative DevicePresentDetour =
            OnNativeDevicePresent;
        private static readonly DevicePresentExNative DevicePresentExDetour =
            OnNativeDevicePresentEx;
        private static readonly SwapChainPresentNative SwapChainPresentDetour =
            OnNativeSwapChainPresent;

        private static readonly IntPtr DevicePresentDetourPointer =
            Marshal.GetFunctionPointerForDelegate(DevicePresentDetour);
        private static readonly IntPtr DevicePresentExDetourPointer =
            Marshal.GetFunctionPointerForDelegate(DevicePresentExDetour);
        private static readonly IntPtr SwapChainPresentDetourPointer =
            Marshal.GetFunctionPointerForDelegate(SwapChainPresentDetour);

        private static Main _presentHookOwner;
        private static DevicePresentNative _originalDevicePresent;
        private static DevicePresentExNative _originalDevicePresentEx;
        private static SwapChainPresentNative _originalSwapChainPresent;
        private static SwapChainGetDeviceNative _swapChainGetDevice;

        private IntPtr _d3dDevicePointer;
        private IntPtr _devicePresentSlot;
        private IntPtr _devicePresentOriginalPointer;
        private IntPtr _deviceExPresentSlot;
        private IntPtr _deviceExPresentOriginalPointer;
        private IntPtr _swapChainPresentSlot;
        private IntPtr _swapChainPresentOriginalPointer;
        private bool _devicePresentHookInstalled;
        private bool _deviceExPresentHookInstalled;
        private bool _swapChainPresentHookInstalled;
        private bool _nativePresentHooksInstalled;
        private object _swapChainReference;

        private long _lastVulkanFrameId = long.MinValue;

        private VulkanRenderer _renderer;

        private bool _initializationAttempted;
        private bool _renderFailed;

        private static readonly string DiagnosticsPath =
            Path.Combine(Path.GetTempPath(), "BveVulkan.log");

        private static readonly string RenderErrorPath =
            Path.Combine(Path.GetTempPath(), "BveVulkan-render-error.txt");

        private bool _customRenderingEnabled;

        private ContextMenuStrip _renderContextMenu;
        private ToolStripSeparator _renderMenuSeparator;
        private ToolStripMenuItem _renderToggleItem;

        private ModelCapture _modelCapture;

        private static readonly BindingFlags StaticMemberFlags =
            BindingFlags.Static |
            BindingFlags.Public |
            BindingFlags.NonPublic |
            BindingFlags.FlattenHierarchy;

        private static readonly BindingFlags InstanceMemberFlags =
            BindingFlags.Instance |
            BindingFlags.Public |
            BindingFlags.NonPublic |
            BindingFlags.DeclaredOnly;

        public Main(PluginBuilder builder) : base(builder)
        {
            _modelCapture = new ModelCapture(BveHacker.BveTypes);
        }

        // =========================================================
        // Replace native Direct3D9 Present calls with Vulkan
        // =========================================================

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool VirtualProtect(
            IntPtr address,
            UIntPtr size,
            uint newProtection,
            out uint oldProtection);

        private void InstallNativePresentHooks()
        {
            if (_nativePresentHooksInstalled)
                return;

            if (_presentHookOwner != null && _presentHookOwner != this)
            {
                throw new InvalidOperationException(
                    "Another BveVulkan instance already owns the D3D9 Present hook.");
            }

            object provider = ReadStaticMember(
                typeof(Direct3DProvider),
                "Instance");

            if (provider == null)
                throw new InvalidOperationException(
                    "Direct3DProvider.Instance is null.");

            object device = ReadInstanceMember(provider, "Device");
            if (device == null)
                throw new InvalidOperationException(
                    "Direct3DProvider.Device is null.");

            _d3dDevicePointer = GetComPointer(device);
            if (_d3dDevicePointer == IntPtr.Zero)
                throw new InvalidOperationException(
                    "SlimDX Device.ComPointer is null.");

            _presentHookOwner = this;

            try
            {
                IntPtr deviceVTable = Marshal.ReadIntPtr(_d3dDevicePointer);
                _devicePresentSlot = IntPtr.Add(
                    deviceVTable,
                    DevicePresentVTableIndex * IntPtr.Size);

                _devicePresentOriginalPointer =
                    Marshal.ReadIntPtr(_devicePresentSlot);

                if (_devicePresentOriginalPointer == DevicePresentDetourPointer)
                {
                    throw new InvalidOperationException(
                        "IDirect3DDevice9::Present is already hooked.");
                }

                _originalDevicePresent =
                    (DevicePresentNative)Marshal.GetDelegateForFunctionPointer(
                        _devicePresentOriginalPointer,
                        typeof(DevicePresentNative));

                WriteVTableEntry(
                    _devicePresentSlot,
                    DevicePresentDetourPointer);
                _devicePresentHookInstalled = true;

                // DeviceEx inherits the complete Device9 vtable. PresentEx is
                // appended at slot 121 in IDirect3DDevice9Ex.
                if (device.GetType().Name.Contains("DeviceEx"))
                {
                    _deviceExPresentSlot = IntPtr.Add(
                        deviceVTable,
                        DeviceExPresentVTableIndex * IntPtr.Size);

                    _deviceExPresentOriginalPointer =
                        Marshal.ReadIntPtr(_deviceExPresentSlot);

                    if (_deviceExPresentOriginalPointer == DevicePresentExDetourPointer)
                    {
                        throw new InvalidOperationException(
                            "IDirect3DDevice9Ex::PresentEx is already hooked.");
                    }

                    _originalDevicePresentEx =
                        (DevicePresentExNative)Marshal.GetDelegateForFunctionPointer(
                            _deviceExPresentOriginalPointer,
                            typeof(DevicePresentExNative));

                    WriteVTableEntry(
                        _deviceExPresentSlot,
                        DevicePresentExDetourPointer);
                    _deviceExPresentHookInstalled = true;
                }

                // Device.Present(flags) internally gets swap chain 0 and calls
                // IDirect3DSwapChain9::Present. Hook that native COM entry too.
                MethodInfo getSwapChain = device.GetType().GetMethod(
                    "GetSwapChain",
                    BindingFlags.Instance |
                    BindingFlags.Public |
                    BindingFlags.NonPublic,
                    null,
                    new[] { typeof(int) },
                    null);

                if (getSwapChain == null)
                {
                    throw new MissingMethodException(
                        device.GetType().FullName,
                        "GetSwapChain(Int32)");
                }

                _swapChainReference = getSwapChain.Invoke(
                    device,
                    new object[] { 0 });

                if (_swapChainReference == null)
                {
                    throw new InvalidOperationException(
                        "Direct3D device returned a null primary swap chain.");
                }

                IntPtr swapChainPointer = GetComPointer(_swapChainReference);
                IntPtr swapChainVTable = Marshal.ReadIntPtr(swapChainPointer);

                _swapChainPresentSlot = IntPtr.Add(
                    swapChainVTable,
                    SwapChainPresentVTableIndex * IntPtr.Size);

                _swapChainPresentOriginalPointer =
                    Marshal.ReadIntPtr(_swapChainPresentSlot);

                if (_swapChainPresentOriginalPointer == SwapChainPresentDetourPointer)
                {
                    throw new InvalidOperationException(
                        "IDirect3DSwapChain9::Present is already hooked.");
                }

                _originalSwapChainPresent =
                    (SwapChainPresentNative)Marshal.GetDelegateForFunctionPointer(
                        _swapChainPresentOriginalPointer,
                        typeof(SwapChainPresentNative));

                IntPtr getDevicePointer = Marshal.ReadIntPtr(
                    swapChainVTable,
                    SwapChainGetDeviceVTableIndex * IntPtr.Size);

                _swapChainGetDevice =
                    (SwapChainGetDeviceNative)Marshal.GetDelegateForFunctionPointer(
                        getDevicePointer,
                        typeof(SwapChainGetDeviceNative));

                WriteVTableEntry(
                    _swapChainPresentSlot,
                    SwapChainPresentDetourPointer);
                _swapChainPresentHookInstalled = true;

                _nativePresentHooksInstalled = true;
            }
            catch
            {
                RestoreNativePresentHooks();
                throw;
            }
        }

        private static IntPtr GetComPointer(object slimDxObject)
        {
            if (slimDxObject == null)
                return IntPtr.Zero;

            PropertyInfo property = slimDxObject.GetType().GetProperty(
                "ComPointer",
                BindingFlags.Instance |
                BindingFlags.Public |
                BindingFlags.NonPublic);

            if (property == null || property.PropertyType != typeof(IntPtr))
            {
                throw new MissingMemberException(
                    slimDxObject.GetType().FullName,
                    "ComPointer");
            }

            return (IntPtr)property.GetValue(slimDxObject, null);
        }

        private static void WriteVTableEntry(IntPtr slot, IntPtr value)
        {
            UIntPtr size = new UIntPtr((uint)IntPtr.Size);
            uint oldProtection;

            if (!VirtualProtect(
                    slot,
                    size,
                    PageExecuteReadWrite,
                    out oldProtection))
            {
                throw new InvalidOperationException(
                    "VirtualProtect failed while changing a Direct3D9 vtable entry. Win32Error=" +
                    Marshal.GetLastWin32Error());
            }

            try
            {
                Marshal.WriteIntPtr(slot, value);
            }
            finally
            {
                uint ignored;
                VirtualProtect(slot, size, oldProtection, out ignored);
            }
        }

        private static void RestoreVTableEntry(
            IntPtr slot,
            IntPtr detour,
            IntPtr original)
        {
            if (slot == IntPtr.Zero || original == IntPtr.Zero)
                return;

            try
            {
                if (Marshal.ReadIntPtr(slot) == detour)
                    WriteVTableEntry(slot, original);
            }
            catch
            {
                // Do not throw while unloading the plugin.
            }
        }

        private static int OnNativeDevicePresent(
            IntPtr self,
            IntPtr sourceRect,
            IntPtr destinationRect,
            IntPtr windowOverride,
            IntPtr dirtyRegion)
        {
            Main owner = _presentHookOwner;

            if (owner != null &&
                self == owner._d3dDevicePointer &&
                owner.TryRenderVulkanForPresent())
            {
                return HResultOk;
            }

            DevicePresentNative original = _originalDevicePresent;
            return original != null
                ? original(self, sourceRect, destinationRect, windowOverride, dirtyRegion)
                : HResultFail;
        }

        private static int OnNativeDevicePresentEx(
            IntPtr self,
            IntPtr sourceRect,
            IntPtr destinationRect,
            IntPtr windowOverride,
            IntPtr dirtyRegion,
            uint flags)
        {
            Main owner = _presentHookOwner;

            if (owner != null &&
                self == owner._d3dDevicePointer &&
                owner.TryRenderVulkanForPresent())
            {
                return HResultOk;
            }

            DevicePresentExNative original = _originalDevicePresentEx;
            return original != null
                ? original(self, sourceRect, destinationRect, windowOverride, dirtyRegion, flags)
                : HResultFail;
        }

        private static int OnNativeSwapChainPresent(
            IntPtr self,
            IntPtr sourceRect,
            IntPtr destinationRect,
            IntPtr windowOverride,
            IntPtr dirtyRegion,
            uint flags)
        {
            Main owner = _presentHookOwner;
            SwapChainPresentNative original = _originalSwapChainPresent;

            if (original == null)
                return HResultFail;

            if (owner == null || !owner._customRenderingEnabled ||
                owner._renderFailed || owner._renderer == null)
            {
                return original(
                    self,
                    sourceRect,
                    destinationRect,
                    windowOverride,
                    dirtyRegion,
                    flags);
            }

            IntPtr parentDevice = IntPtr.Zero;

            try
            {
                SwapChainGetDeviceNative getDevice = _swapChainGetDevice;
                if (getDevice == null || getDevice(self, out parentDevice) < 0)
                {
                    return original(
                        self,
                        sourceRect,
                        destinationRect,
                        windowOverride,
                        dirtyRegion,
                        flags);
                }

                if (parentDevice != owner._d3dDevicePointer ||
                    !owner.TryRenderVulkanForPresent())
                {
                    return original(
                        self,
                        sourceRect,
                        destinationRect,
                        windowOverride,
                        dirtyRegion,
                        flags);
                }

                return HResultOk;
            }
            catch
            {
                return original(
                    self,
                    sourceRect,
                    destinationRect,
                    windowOverride,
                    dirtyRegion,
                    flags);
            }
            finally
            {
                if (parentDevice != IntPtr.Zero)
                    ReleaseComPointer(parentDevice);
            }
        }

        private static void ReleaseComPointer(IntPtr comPointer)
        {
            try
            {
                IntPtr vTable = Marshal.ReadIntPtr(comPointer);
                IntPtr releasePointer = Marshal.ReadIntPtr(
                    vTable,
                    UnknownReleaseVTableIndex * IntPtr.Size);

                ComReleaseNative release =
                    (ComReleaseNative)Marshal.GetDelegateForFunctionPointer(
                        releasePointer,
                        typeof(ComReleaseNative));

                release(comPointer);
            }
            catch
            {
            }
        }

        private bool TryRenderVulkanForPresent()
        {
            if (!_customRenderingEnabled || _renderFailed || _renderer == null)
                return false;

            try
            {
                FrameSnapshot snapshot = _modelCapture != null
                    ? _modelCapture.LatestFrame
                    : null;

                long frameId = snapshot != null ? snapshot.FrameId : -1L;

                if (frameId != _lastVulkanFrameId)
                {
                    _renderer.SetFrameSnapshot(snapshot);
                    _renderer.RenderFrame();
                    _lastVulkanFrameId = frameId;
                }

                // Keep the last Vulkan image visible when BVE issues an
                // additional Present for the same captured frame.
                return true;
            }
            catch (Exception ex)
            {
                DisableRenderingAfterError(ex);
                return false;
            }
        }

        private void RestoreNativePresentHooks()
        {
            _customRenderingEnabled = false;

            if (_swapChainPresentHookInstalled)
            {
                RestoreVTableEntry(
                    _swapChainPresentSlot,
                    SwapChainPresentDetourPointer,
                    _swapChainPresentOriginalPointer);
                _swapChainPresentHookInstalled = false;
            }

            if (_deviceExPresentHookInstalled)
            {
                RestoreVTableEntry(
                    _deviceExPresentSlot,
                    DevicePresentExDetourPointer,
                    _deviceExPresentOriginalPointer);
                _deviceExPresentHookInstalled = false;
            }

            if (_devicePresentHookInstalled)
            {
                RestoreVTableEntry(
                    _devicePresentSlot,
                    DevicePresentDetourPointer,
                    _devicePresentOriginalPointer);
                _devicePresentHookInstalled = false;
            }

            _nativePresentHooksInstalled = false;
            _swapChainReference = null;

            if (_presentHookOwner == this)
                _presentHookOwner = null;
        }

        private static object ReadStaticMember(Type type, string name)
        {
            PropertyInfo property = type.GetProperty(name, StaticMemberFlags);

            if (property != null &&
                property.GetIndexParameters().Length == 0)
            {
                return property.GetValue(null, null);
            }

            FieldInfo field = type.GetField(name, StaticMemberFlags);

            if (field != null)
                return field.GetValue(null);

            throw new MissingMemberException(type.FullName, name);
        }

        private static object ReadInstanceMember(object target, string name)
        {
            if (target == null)
                return null;

            for (Type type = target.GetType(); type != null; type = type.BaseType)
            {
                PropertyInfo property = type.GetProperty(
                    name,
                    InstanceMemberFlags);

                if (property != null &&
                    property.CanRead &&
                    property.GetIndexParameters().Length == 0)
                {
                    return property.GetValue(target, null);
                }

                FieldInfo field = type.GetField(name, InstanceMemberFlags);

                if (field != null)
                    return field.GetValue(target);
            }

            throw new MissingMemberException(target.GetType().FullName, name);
        }

        private void DisableRenderingAfterError(Exception ex)
        {
            _renderFailed = true;
            _customRenderingEnabled = false;

            // 標準描画へ戻すときはModel.Drawの抑制も解除する。
            if (_modelCapture != null)
            {
                _modelCapture.CaptureEnabled = false;
                _modelCapture.SuppressOriginalModelDraw = false;
            }

            if (_renderToggleItem != null)
                _renderToggleItem.Checked = false;

            try
            {
                File.WriteAllText(RenderErrorPath, ex.ToString());
            }
            catch
            {
            }

            try
            {
                _renderer?.Dispose();
            }
            catch
            {
            }

            _renderer = null;

            MessageBox.Show(
                ex.ToString(),
                "BveVulkan - Rendering Error",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }

        // =========================================================
        // Initialization
        // =========================================================

        public override void Tick(TimeSpan elapsed)
        {
            if (_initializationAttempted)
                return;

            Form mainForm = BveHacker.MainForm.Src as Form;

            if (mainForm == null ||
                !mainForm.IsHandleCreated ||
                mainForm.ClientSize.Width <= 0 ||
                mainForm.ClientSize.Height <= 0)
            {
                return;
            }

            _initializationAttempted = true;

            VulkanRenderer renderer = new VulkanRenderer();

            try
            {
                string diagnostics = renderer.Initialize(
                    mainForm.Handle,
                    (uint)mainForm.ClientSize.Width,
                    (uint)mainForm.ClientSize.Height);

                _renderer = renderer;

                File.WriteAllText(DiagnosticsPath, diagnostics);

                MessageBox.Show(
                    "BveVulkan initialization completed!\n\n" +
                    "Vulkan Renderer is ready.\n\n" +
                    $"Diagnostics: {DiagnosticsPath}",
                    "BveVulkan",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                try
                {
                    renderer.Dispose();
                }
                catch
                {
                }

                string error = ex.ToString();

                try
                {
                    File.WriteAllText(DiagnosticsPath, error);
                }
                catch
                {
                }

                MessageBox.Show(
                    error,
                    "BveVulkan - Initialization Error",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }

            if (_renderer != null)
                InstallRenderToggle(mainForm);
        }

        // =========================================================
        // Disposal
        // =========================================================

        public override void Dispose()
        {
            // Restore native Direct3D9 presentation before releasing captured
            // state or Vulkan resources.
            RestoreNativePresentHooks();

            _modelCapture?.Dispose();
            _modelCapture = null;

            _renderer?.Dispose();
            _renderer = null;

            if (_renderContextMenu != null)
            {
                if (_renderToggleItem != null)
                    _renderContextMenu.Items.Remove(_renderToggleItem);

                if (_renderMenuSeparator != null)
                    _renderContextMenu.Items.Remove(_renderMenuSeparator);
            }

            _renderToggleItem?.Dispose();
            _renderMenuSeparator?.Dispose();

            _renderToggleItem = null;
            _renderMenuSeparator = null;
            _renderContextMenu = null;
        }

        private void InstallRenderToggle(Form mainForm)
        {
            ContextMenuStrip menu = FindBveContextMenu(mainForm);

            if (menu == null)
            {
                throw new InvalidOperationException(
                    "BVEのMainFormのContextMenuStripがありません");
            }

            _renderContextMenu = menu;
            _renderMenuSeparator = new ToolStripSeparator();

            _renderToggleItem = new ToolStripMenuItem("BveVulkan")
            {
                Name = "BveVulkan.ToggleRendering",
                CheckOnClick = true,
                Checked = false,
                ToolTipText = "VulkanRendererのON/OFF"
            };

            _renderToggleItem.CheckedChanged += (sender, e) =>
            {
                bool enable = _renderToggleItem.Checked;

                if (enable)
                {
                    // D3D9 Presentを確実に止められることを確認してから
                    // Model.Drawの抑制とVulkan描画を有効化する。
                    try
                    {
                        InstallNativePresentHooks();
                    }
                    catch (Exception ex)
                    {
                        _customRenderingEnabled = false;
                        _renderToggleItem.Checked = false;

                        MessageBox.Show(
                            "Direct3D9のネイティブPresentフックを設定できませんでした。\n\n" +
                            ex,
                            "BveVulkan",
                            MessageBoxButtons.OK,
                            MessageBoxIcon.Error);
                        return;
                    }
                }

                _customRenderingEnabled = enable;
                if (enable)
                    _lastVulkanFrameId = long.MinValue;

                if (_modelCapture != null)
                {
                    _modelCapture.CaptureEnabled = enable;
                    _modelCapture.SuppressOriginalModelDraw = enable;
                }
            };

            int bveExIndex = -1;

            for (int i = 0; i < menu.Items.Count; i++)
            {
                if (menu.Items[i] is ToolStripMenuItem item &&
                    item.Text.Contains("BveEX") &&
                    item.Text.Contains("バージョン情報"))
                {
                    bveExIndex = i;
                    break;
                }
            }

            if (bveExIndex < 0)
            {
                throw new InvalidOperationException(
                    "BveEX menu item was not found.");
            }

            menu.Items.Insert(bveExIndex + 1, _renderMenuSeparator);
            menu.Items.Insert(bveExIndex + 2, _renderToggleItem);
        }

        private static ContextMenuStrip FindBveContextMenu(Form mainForm)
        {
            const BindingFlags flags =
                BindingFlags.Instance |
                BindingFlags.Public |
                BindingFlags.NonPublic |
                BindingFlags.DeclaredOnly;

            for (Type type = mainForm.GetType();
                 type != null;
                 type = type.BaseType)
            {
                foreach (FieldInfo field in type.GetFields(flags))
                {
                    if (!typeof(ContextMenuStrip).IsAssignableFrom(field.FieldType))
                        continue;

                    ContextMenuStrip menu =
                        field.GetValue(mainForm) as ContextMenuStrip;

                    if (menu != null)
                        return menu;
                }
            }

            return null;
        }
    }
}
