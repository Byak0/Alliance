# Compiles a Bannerlord .rs shader with the D3D compiler, to reproduce shader compile
# errors without launching the game.
param(
    [string]$SourcePath = "$env:BANNERLORD_GAME_DIR\Shaders\Sources\al_impostor_batch_gbuffer.rs",
    [string]$EntryPoint = "main_vs",
    [string]$Target = "vs_5_0",
    [string]$Defines = "VERTEX_SHADER=1;VERTEX_DECLARATION=VDECL_REGULAR"
)

Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
using System.Text;

public class D3DShim
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    public struct D3D_SHADER_MACRO { public string Name; public string Definition; }

    [ComImport, Guid("8BA5FB08-5195-40e2-AC58-0D9865CE0832"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ID3DBlob
    {
        IntPtr GetBufferPointer();
        IntPtr GetBufferSize();
    }

    [DllImport("d3dcompiler_47.dll", CharSet = CharSet.Ansi, CallingConvention = CallingConvention.StdCall)]
    static extern int D3DCompile(
        byte[] pSrcData, IntPtr SrcDataSize, string pSourceName,
        D3D_SHADER_MACRO[] pDefines, IntPtr pInclude,
        string pEntrypoint, string pTarget, uint Flags1, uint Flags2,
        out IntPtr ppCode, out IntPtr ppErrorMsgs);

    // Raw vtable access: ID3DBlob vtable = [QI, AddRef, Release, GetBufferPointer, GetBufferSize]
    delegate IntPtr VtablePtrFn(IntPtr self);
    delegate int VtableIntFn(IntPtr self);
    static IntPtr CallVtable(IntPtr obj, int slot)
    {
        IntPtr vtable = Marshal.ReadIntPtr(obj);
        return Marshal.ReadIntPtr(vtable, slot * IntPtr.Size);
    }

    public static string Compile(string sourcePath, string defines, string entryPoint, string target)
    {
        byte[] source = System.IO.File.ReadAllBytes(sourcePath);
        var macros = new System.Collections.Generic.List<D3D_SHADER_MACRO>();
        foreach (var d in defines.Split(';'))
        {
            if (string.IsNullOrEmpty(d)) continue;
            var parts = d.Split(new[] { '=' }, 2);
            macros.Add(new D3D_SHADER_MACRO { Name = parts[0], Definition = parts.Length > 1 ? parts[1] : "1" });
        }
        macros.Add(new D3D_SHADER_MACRO { Name = null, Definition = null });

        IntPtr code, errors;
        // D3D_COMPILE_STANDARD_FILE_INCLUDE (the built-in handler resolving includes relative to the source file)
        int hr = D3DCompile(source, (IntPtr)source.Length, sourcePath, macros.ToArray(), (IntPtr)1,
                            entryPoint, target, 0, 0, out code, out errors);
        var sb = new StringBuilder();
        sb.AppendFormat("HRESULT: 0x{0:X8}\n", hr);
        if (errors != IntPtr.Zero)
        {
            var getPtr = (VtablePtrFn)Marshal.GetDelegateForFunctionPointer(CallVtable(errors, 3), typeof(VtablePtrFn));
            var getSize = (VtableIntFn)Marshal.GetDelegateForFunctionPointer(CallVtable(errors, 4), typeof(VtableIntFn));
            int size = getSize(errors);
            if (size > 0)
            {
                var bytes = new byte[size];
                Marshal.Copy(getPtr(errors), bytes, 0, size);
                sb.Append(Encoding.ASCII.GetString(bytes).TrimEnd());
            }
            var release = (VtableIntFn)Marshal.GetDelegateForFunctionPointer(CallVtable(errors, 2), typeof(VtableIntFn));
            release(errors);
        }
        else sb.Append("no error blob");
        return sb.ToString();
    }
}
"@

[D3DShim]::Compile($SourcePath, $Defines, $EntryPoint, $Target)
