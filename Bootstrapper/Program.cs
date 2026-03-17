using Newtonsoft.Json;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using static Bootstrapper.WinImports;

namespace Bootstrapper
{
    class Program
    {
        static void Main()
        {
            var currentFolder = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            var bootstrapperSettingsFilePath = Path.Combine(currentFolder, "bootstrapperSettings.json");
            var bootstrapperSettings = JsonConvert.DeserializeObject<BootstrapperSettings>(File.ReadAllText(bootstrapperSettingsFilePath));

            // Prefer attaching to an already-running WoW process.
            // If no WoW exists, launch one and attach to that process.
            var wowProcess = Process.GetProcessesByName("WoW")
                .OrderByDescending(p => p.StartTime)
                .FirstOrDefault();

            if (wowProcess == null)
            {
                var startupInfo = new STARTUPINFO();
                CreateProcess(
                    bootstrapperSettings.PathToWoW,
                    null,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    false,
                    ProcessCreationFlag.CREATE_DEFAULT_ERROR_MODE,
                    IntPtr.Zero,
                    null,
                    ref startupInfo,
                    out PROCESS_INFORMATION processInfo);

                Thread.Sleep(1000);
                wowProcess = Process.GetProcessById((int)processInfo.dwProcessId);
            }

            // get a handle to the target WoW process
            var processHandle = wowProcess.Handle;

            // resolve the file path to Loader.dll relative to our current working directory
            var loaderPath = Path.Combine(currentFolder, "Loader.dll");

            // allocate enough memory to hold the full file path to Loader.dll within the BloogBot process
            var loaderPathPtr = VirtualAllocEx(
                processHandle,
                (IntPtr)0,
                loaderPath.Length,
                MemoryAllocationType.MEM_COMMIT,
                MemoryProtectionType.PAGE_EXECUTE_READWRITE);

            if (loaderPathPtr == IntPtr.Zero)
            {
                var allocError = Marshal.GetLastWin32Error();
                throw new InvalidOperationException($"Failed to allocate memory for Loader.dll, error code: {allocError}");
            }

            // write the file path to Loader.dll to the EoE process's memory
            var bytes = Encoding.Unicode.GetBytes(loaderPath);
            var bytesWritten = 0; // throw away
            var writeSucceeded = WriteProcessMemory(processHandle, loaderPathPtr, bytes, bytes.Length, ref bytesWritten);

            // this seems to help prevent timing issues
            Thread.Sleep(1000);

            if (!writeSucceeded || bytesWritten == 0)
            {
                var writeError = Marshal.GetLastWin32Error();
                throw new InvalidOperationException($"Failed to write Loader.dll into the WoW.exe process, error code: {writeError}");
            }

            // search current process's for the memory address of the LoadLibraryW function within the kernel32.dll module
            var loaderDllPointer = GetProcAddress(GetModuleHandle("kernel32.dll"), "LoadLibraryW");

            // this seems to help prevent timing issues
            Thread.Sleep(1000);

            if (loaderDllPointer == IntPtr.Zero)
            {
                var procAddressError = Marshal.GetLastWin32Error();
                throw new InvalidOperationException($"Failed to get memory address to Loader.dll in the WoW.exe process, error code: {procAddressError}");
            }

            // create a new thread with the execution starting at the LoadLibraryW function, 
            // with the path to our Loader.dll passed as a parameter
            var remoteThreadHandle = CreateRemoteThread(processHandle, (IntPtr)null, (IntPtr)0, loaderDllPointer, loaderPathPtr, 0, (IntPtr)null);

            // this seems to help prevent timing issues
            Thread.Sleep(1000);

            if (remoteThreadHandle == IntPtr.Zero)
            {
                var remoteThreadError = Marshal.GetLastWin32Error();
                throw new InvalidOperationException($"Failed to create remote thread to start execution of Loader.dll in the WoW.exe process, error code: {remoteThreadError}");
            }

            // free the memory that was allocated by VirtualAllocEx
            VirtualFreeEx(processHandle, loaderPathPtr, 0, MemoryFreeType.MEM_RELEASE);
        }
    }
}
