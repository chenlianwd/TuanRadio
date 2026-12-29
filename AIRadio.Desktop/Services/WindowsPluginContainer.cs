using System;
using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using AIRadio.Desktop.Services.Music;

namespace AIRadio.Desktop.Services;

// One stable profile per publisher and provider. Never fall back to an unrestricted process.
internal sealed class WindowsPluginContainer : IDisposable
{
    private nint _sid, _network, _entry, _capabilities;
    private bool _initialized;
    internal nint Attributes { get; private set; }
    internal string Folder { get; }
    internal SecurityIdentifier Identity { get; }

    internal static string ProfileName(VerifiedPlugin plugin)
    {
        var key = plugin.SignerSha256 + ":" + plugin.Manifest.ProviderId;
        return "TuanRadio." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)), 0, 20);
    }

    internal WindowsPluginContainer(VerifiedPlugin plugin, string exe)
    {
        try
        {
            var profile = ProfileName(plugin);
            int hr = CreateAppContainerProfile(profile, profile, "TuanRadio music plugin", 0, 0, out _sid);
            if (hr == unchecked((int)0x800700b7))
                hr = DeriveAppContainerSidFromAppContainerName(profile, out _sid);
            Marshal.ThrowExceptionForHR(hr);
            Identity = new SecurityIdentifier(_sid);
            Marshal.ThrowExceptionForHR(GetAppContainerFolderPath(Identity.Value, out var folder));
            Folder = folder;

            // The staging directory contains only the signed binary. Data and extraction live in the profile.
            var dir = new DirectoryInfo(Path.GetDirectoryName(exe)!);
            var acl = dir.GetAccessControl();
            acl.AddAccessRule(new FileSystemAccessRule(Identity, FileSystemRights.ReadAndExecute,
                InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow));
            dir.SetAccessControl(acl);
            var file = new FileInfo(exe);
            var permissions = file.GetAccessControl();
            permissions.AddAccessRule(new FileSystemAccessRule(Identity, FileSystemRights.ReadAndExecute, AccessControlType.Allow));
            file.SetAccessControl(permissions);

            // internetClient only. No private-network, broad file, or device capabilities.
            if (!ConvertStringSidToSidW("S-1-15-3-1", out _network)) throw new Win32Exception();
            _entry = Marshal.AllocHGlobal(Marshal.SizeOf<SidEntry>());
            Marshal.StructureToPtr(new SidEntry { Sid = _network, Flags = 4 }, _entry, false);
            int size = Marshal.SizeOf<Capabilities>();
            _capabilities = Marshal.AllocHGlobal(size);
            Marshal.StructureToPtr(new Capabilities { AppSid = _sid, List = _entry, Count = 1 }, _capabilities, false);
            nuint bytes = 0;
            InitializeProcThreadAttributeList(0, 1, 0, ref bytes);
            Attributes = Marshal.AllocHGlobal(checked((int)bytes));
            _initialized = InitializeProcThreadAttributeList(Attributes, 1, 0, ref bytes);
            if (!_initialized || !UpdateProcThreadAttribute(Attributes, 0, 0x20009, _capabilities, (nuint)size, 0, 0))
                throw new Win32Exception();
        }
        catch { Dispose(); throw; }
    }

    internal NamedPipeServerStream CreatePipe(string name)
    {
        using var owner = WindowsIdentity.GetCurrent();
        var acl = new PipeSecurity();
        acl.SetSecurityDescriptorSddlForm($"D:P(A;;GA;;;{owner.User!.Value})(A;;GRGW;;;{Identity.Value})");
        var pipe = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, acl,
            HandleInheritability.None, PipeAccessRights.ChangePermissions | PipeAccessRights.TakeOwnership);
        try
        {
            // Set only the mandatory label. Replacing a full SACL requires audit privileges.
            if (!ConvertStringSecurityDescriptorToSecurityDescriptorW("S:(ML;;NW;;;LW)", 1, out var sd, out _))
                throw new Win32Exception();
            try
            {
                if (!GetSecurityDescriptorSacl(sd, out var present, out var label, out _) || !present)
                    throw new Win32Exception();
                var error = SetSecurityInfo(pipe.SafePipeHandle, 6, 0x10, 0, 0, 0, label);
                if (error != 0) throw new Win32Exception(error);
            }
            finally { LocalFree(sd); }
            return pipe;
        }
        catch { pipe.Dispose(); throw; }
    }

    // Check the suspended process itself, before allowing any plugin code to execute.
    internal void VerifyIdentity(nint process)
    {
        if (!OpenProcessToken(process, 8, out var token)) throw new Win32Exception();
        using (token)
        {
            const int tokenAppContainerSid = 31;
            var buffer = Marshal.AllocHGlobal(128);
            try
            {
                if (!GetTokenInformation(token, tokenAppContainerSid, buffer, 128, out _))
                    throw new Win32Exception();
                var sid = Marshal.ReadIntPtr(buffer);
                if (sid == 0 || !Identity.Equals(new SecurityIdentifier(sid)))
                    throw new UnauthorizedAccessException("Unexpected plugin container");
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }

    public void Dispose()
    {
        if (_initialized) DeleteProcThreadAttributeList(Attributes);
        Marshal.FreeHGlobal(Attributes);
        Marshal.FreeHGlobal(_capabilities);
        Marshal.FreeHGlobal(_entry);
        if (_network != 0) LocalFree(_network);
        if (_sid != 0) FreeSid(_sid);
        Attributes = _capabilities = _entry = _network = _sid = 0;
        _initialized = false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SidEntry { public nint Sid; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Capabilities { public nint AppSid, List; public uint Count, Reserved; }

    [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int CreateAppContainerProfile(string name, string title, string description, nint capabilities, uint count, out nint sid);
    [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int DeriveAppContainerSidFromAppContainerName(string name, out nint sid);
    [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetAppContainerFolderPath(string sid, [MarshalAs(UnmanagedType.LPWStr)] out string path);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool ConvertStringSidToSidW(string value, out nint sid);
    [DllImport("advapi32.dll")] private static extern nint FreeSid(nint sid);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(nint process, uint access, out Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token,
        int type, nint buffer, int size, out int written);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string sddl, int revision, out nint descriptor, out int size);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetSecurityDescriptorSacl(nint sd, out bool present, out nint sacl, out bool defaulted);
    [DllImport("advapi32.dll")]
    private static extern int SetSecurityInfo(Microsoft.Win32.SafeHandles.SafePipeHandle handle, int type, int info, nint owner, nint group, nint dacl, nint sacl);
    [DllImport("kernel32.dll")] private static extern nint LocalFree(nint memory);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nuint bytes);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(nint list, uint flags, nuint attribute, nint value, nuint size, nint previous, nint returned);
    [DllImport("kernel32.dll")] private static extern void DeleteProcThreadAttributeList(nint list);
}
