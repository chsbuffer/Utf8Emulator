using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace LEProc
{
    internal static class Program
    {
        const uint CodePage = 65001;

        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length == 0)
            {
                Console.Error.WriteLine("Usage: LEProc.exe <path> [args]");
                Console.Error.WriteLine("Runs the target application with UTF-8 (65001) as the Active Code Page.");
                return 1;
            }

            string targetPath = ResolveTarget(args[0]);
            if (targetPath == null)
            {
                Console.Error.WriteLine($"File not found: {args[0]}");
                return 1;
            }

            string exeDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            bool targetIs64 = PeHelper.Is64Bit(targetPath);
            bool selfIs64 = Environment.Is64BitProcess;

            // Architecture mismatch → delegate to the matching exe
            if (targetIs64 != selfIs64)
            {
                string other = Path.Combine(exeDir, targetIs64 ? "LEProc64.exe" : "LEProc32.exe");
                if (!File.Exists(other))
                {
                    Console.Error.WriteLine($"Need {Path.GetFileName(other)} for {(targetIs64 ? "x64" : "x86")} targets, but it was not found.");
                    return 1;
                }
                var psi = new ProcessStartInfo
                {
                    FileName = other,
                    Arguments = string.Join(" ", args.Select(a => a.Contains(" ") ? $"\"{a}\"" : a)),
                    UseShellExecute = false
                };
                var p = Process.Start(psi);
                p.WaitForExit();
                return p.ExitCode;
            }

            // Same architecture — inject directly
            string hookDll = Path.Combine(exeDir, selfIs64 ? "LRHookx64.dll" : "LRHookx32.dll");
            if (!File.Exists(hookDll))
            {
                Console.Error.WriteLine($"Hook DLL not found: {hookDll}");
                return 1;
            }

            string commandLine = $"\"{targetPath}\"";
            if (args.Length > 1)
                commandLine += " " + string.Join(" ", args.Skip(1));

            // Set environment variables in binary format matching LR's C++ cast convention
            uint lcid = (uint)System.Globalization.CultureInfo.CurrentCulture.LCID;
            int bias = (int)TimeZoneInfo.Local.BaseUtcOffset.TotalMinutes;

            SetBinaryEnvVar("LRCodePage", CodePage);
            SetBinaryEnvVar("LRLCID", lcid);
            SetBinaryEnvVar("LRBIAS", bias);

            var si = new Native.STARTUPINFO { cb = Marshal.SizeOf<Native.STARTUPINFO>() };
            if (!Native.CreateProcessW(
                    targetPath, commandLine,
                    IntPtr.Zero, IntPtr.Zero, false,
                    Native.CREATE_SUSPENDED | Native.CREATE_DEFAULT_ERROR_MODE,
                    IntPtr.Zero, null,
                    ref si, out var pi))
            {
                int err = Marshal.GetLastWin32Error();
                Console.Error.WriteLine($"CreateProcess failed: {new Win32Exception(err).Message}");
                return err;
            }

            try
            {
                Injector.Inject(pi.hProcess, hookDll);
                Native.ResumeThread(pi.hThread);
                Native.WaitForSingleObject(pi.hProcess, 0xFFFFFFFF);
                Native.GetExitCodeProcess(pi.hProcess, out uint exitCode);
                return (int)exitCode;
            }
            catch (Exception ex)
            {
                Native.TerminateProcess(pi.hProcess, 1);
                Console.Error.WriteLine($"Injection failed: {ex.Message}");
                return 1;
            }
            finally
            {
                Native.CloseHandle(pi.hThread);
                Native.CloseHandle(pi.hProcess);
            }
        }

        /// <summary>
        /// Resolve a target executable the same way Windows does:
        ///   • If the argument contains a path separator or is rooted, treat as a direct path.
        ///   • Otherwise search CWD then each PATH directory, appending PATHEXT
        ///     extensions when the argument has no extension.
        /// Returns the full path, or null if not found.
        /// </summary>
        static string ResolveTarget(string arg)
        {
            // Direct / relative path — resolve against CWD
            if (arg.IndexOfAny(new[] { '\\', '/' }) >= 0 || Path.IsPathRooted(arg))
            {
                string full = Path.GetFullPath(arg);
                return File.Exists(full) ? full : null;
            }

            // Bare name — search CWD + PATH
            var dirs = new[] { Environment.CurrentDirectory }
                .Concat((Environment.GetEnvironmentVariable("PATH") ?? "")
                    .Split(new[] { Path.PathSeparator }, StringSplitOptions.RemoveEmptyEntries));

            // If the name already has an extension, try it as-is only;
            // otherwise try as-is first, then each PATHEXT extension.
            string[] exts = Path.HasExtension(arg)
                ? new[] { "" }
                : new[] { "" }.Concat(
                      (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD")
                          .Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                  .ToArray();

            foreach (string dir in dirs)
            {
                foreach (string ext in exts)
                {
                    string candidate = Path.Combine(dir, arg + ext);
                    if (File.Exists(candidate))
                        return Path.GetFullPath(candidate);
                }
            }

            return null;
        }

        static void SetBinaryEnvVar(string name, int value) => SetBinaryEnvVar(name, unchecked((uint)value));

        static void SetBinaryEnvVar(string name, uint value)
        {
            if (value == 0) { Environment.SetEnvironmentVariable(name, null); return; }
            char lo = (char)(value & 0xFFFF);
            char hi = (char)(value >> 16);
            Environment.SetEnvironmentVariable(name, hi == 0 ? new string(lo, 1) : new string(new[] { lo, hi }));
        }
    }

    /// <summary>
    /// Same-architecture DLL injection via CreateRemoteThread + LoadLibraryW.
    /// </summary>
    internal static class Injector
    {
        public static void Inject(IntPtr hProcess, string dllPath)
        {
            // Same-arch: LoadLibraryW address is identical across all processes
            IntPtr loadLib = Native.GetProcAddress(Native.GetModuleHandle("kernel32.dll"), "LoadLibraryW");
            if (loadLib == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "GetProcAddress(LoadLibraryW) failed");

            byte[] pathBytes = Encoding.Unicode.GetBytes(dllPath + "\0");

            IntPtr mem = Native.VirtualAllocEx(hProcess, IntPtr.Zero, (uint)pathBytes.Length,
                Native.MEM_COMMIT | Native.MEM_RESERVE, Native.PAGE_READWRITE);
            if (mem == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "VirtualAllocEx failed");

            if (!Native.WriteProcessMemory(hProcess, mem, pathBytes, (uint)pathBytes.Length, out _))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "WriteProcessMemory failed");

            IntPtr hThread = Native.CreateRemoteThread(hProcess, IntPtr.Zero, 0, loadLib, mem, 0, out _);
            if (hThread == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateRemoteThread failed");

            Native.WaitForSingleObject(hThread, 10000);
            Native.CloseHandle(hThread);
            Native.VirtualFreeEx(hProcess, mem, 0, Native.MEM_RELEASE);
        }
    }

    internal static class PeHelper
    {
        public static bool Is64Bit(string path)
        {
            using (var fs = File.OpenRead(path))
            using (var br = new BinaryReader(fs))
            {
                if (br.ReadUInt16() != 0x5A4D) throw new Exception("Not a valid PE file");
                fs.Seek(0x3C, SeekOrigin.Begin);
                fs.Seek(br.ReadInt32(), SeekOrigin.Begin);
                if (br.ReadUInt32() != 0x00004550) throw new Exception("Invalid PE signature");
                return br.ReadUInt16() == 0x8664;
            }
        }
    }

    internal static class Native
    {
        public const uint CREATE_SUSPENDED = 0x00000004;
        public const uint CREATE_DEFAULT_ERROR_MODE = 0x04000000;
        public const uint MEM_COMMIT = 0x1000;
        public const uint MEM_RESERVE = 0x2000;
        public const uint MEM_RELEASE = 0x8000;
        public const uint PAGE_READWRITE = 0x04;

        [StructLayout(LayoutKind.Sequential)]
        public struct STARTUPINFO
        {
            public int cb; public string lpReserved, lpDesktop, lpTitle;
            public uint dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
            public short wShowWindow, cbReserved2;
            public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct PROCESS_INFORMATION
        {
            public IntPtr hProcess, hThread;
            public uint dwProcessId, dwThreadId;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool CreateProcessW(string lpApp, string lpCmd, IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr env, string dir, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern uint ResumeThread(IntPtr h);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern uint WaitForSingleObject(IntPtr h, uint ms);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern bool GetExitCodeProcess(IntPtr h, out uint code);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern bool TerminateProcess(IntPtr h, uint code);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr VirtualAllocEx(IntPtr hp, IntPtr addr, uint sz, uint type, uint prot);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern bool VirtualFreeEx(IntPtr hp, IntPtr addr, uint sz, uint type);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern bool WriteProcessMemory(IntPtr hp, IntPtr addr, byte[] buf, uint sz, out uint written);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr CreateRemoteThread(IntPtr hp, IntPtr attr, uint stack, IntPtr start, IntPtr param, uint flags, out uint tid);
        [DllImport("kernel32.dll", CharSet = CharSet.Auto)] public static extern IntPtr GetModuleHandle(string name);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)] public static extern IntPtr GetProcAddress(IntPtr hMod, string name);
    }
}
