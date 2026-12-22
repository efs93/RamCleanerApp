using System.Runtime.InteropServices;
using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using System.Runtime.Versioning;

// Punto de entrada para Windows: limpia manualmente o administra la tarea de inicio.
[SupportedOSPlatform("windows")]
internal static class Program
{
    // Valores de privilegio y comandos usados por las API nativas de Windows.
    private const int SeProfileSingleProcessPrivilege = 13;
    private const int SystemMemoryListInformation = 80;
    private const int MemoryPurgeStandbyList = 4;
    private const string StartupTaskName = "RamCleaner - Limpiar memoria Standby";

    // Estructura requerida por GlobalMemoryStatusEx para consultar memoria fisica.
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }

    // Obtiene el estado global de memoria del sistema operativo.
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetConsoleWindow();

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr window, int command);

    // Habilita en el proceso el privilegio necesario para solicitar la limpieza.
    [DllImport("ntdll.dll")]
    private static extern uint RtlAdjustPrivilege(
        int privilege,
        bool enable,
        bool currentThread,
        out bool enabled);

    // Envia a Windows la solicitud de vaciar la lista Standby.
    [DllImport("ntdll.dll")]
    private static extern int NtSetSystemInformation(
        int systemInformationClass,
        IntPtr systemInformation,
        int systemInformationLength);

    // Enruta los argumentos: instalacion, eliminacion, ejecucion automatica o manual.
    public static int Main(string[] args)
    {
        if (args.Length > 0)
        {
            return args[0].ToLowerInvariant() switch
            {
                "--install-startup" => ConfigureStartup(install: true),
                "--remove-startup" => ConfigureStartup(install: false),
                "--clean" => CleanMemorySilently(),
                _ => ShowUsage()
            };
        }

        return CleanMemory(waitBeforeExit: true);
    }

    private static int CleanMemorySilently()
    {
        IntPtr consoleWindow = GetConsoleWindow();
        if (consoleWindow != IntPtr.Zero)
        {
            ShowWindow(consoleWindow, 0);
        }

        return CleanMemory(waitBeforeExit: false);
    }

    // Consulta memoria, valida elevacion, habilita el privilegio y solicita vaciar Standby.
    // La recoleccion GC solo afecta a este proceso; no limpia la memoria de otras aplicaciones.
    private static int CleanMemory(bool waitBeforeExit)
    {
        Console.WriteLine("RamCleanerApp");

        bool isAdministrator = new WindowsPrincipal(WindowsIdentity.GetCurrent())
            .IsInRole(WindowsBuiltInRole.Administrator);
        Console.WriteLine(isAdministrator
            ? "Permisos: Administrador"
            : "Permisos: Usuario normal");

        // Guarda una medida inicial y libera objetos administrados no utilizados de este programa.
        MemoryStatusEx before = GetMemoryStatus();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        if (!isAdministrator)
        {
            Console.WriteLine("Ejecuta el programa como administrador.");
            if (waitBeforeExit)
            {
                WaitBeforeExit();
            }
            return 1;
        }

        // Solicita el privilegio del sistema requerido por la operacion nativa.
        uint privilegeStatus = RtlAdjustPrivilege(
            SeProfileSingleProcessPrivilege,
            true,
            false,
            out bool privilegeEnabled);

        Console.WriteLine(
            privilegeEnabled
                ? "Privilegio del sistema: habilitado"
                : $"Privilegio del sistema: no disponible (NTSTATUS 0x{privilegeStatus:X8})");

        // Reserva el entero que Windows espera para seleccionar MemoryPurgeStandbyList.
        int command = MemoryPurgeStandbyList;
        IntPtr buffer = Marshal.AllocHGlobal(sizeof(int));

        try
        {
            Marshal.WriteInt32(buffer, command);
            // Pide a Windows purgar la lista Standby; el resultado NTSTATUS indica si acepto la peticion.
            int status = NtSetSystemInformation(
                SystemMemoryListInformation,
                buffer,
                sizeof(int));

            if ((uint)status >= 0xC0000000u)
            {
                Console.WriteLine($"Windows rechazo la limpieza (NTSTATUS 0x{status & 0xFFFFFFFF:X8}).");
            }
            else
            {
                Console.WriteLine("La limpieza de la lista Standby fue aceptada por Windows.");
            }
        }
        finally
        {
            // Libera siempre la memoria nativa reservada, incluso si la llamada falla.
            Marshal.FreeHGlobal(buffer);
        }

        // Muestra la memoria fisica disponible tras la solicitud; Windows puede reutilizarla enseguida.
        MemoryStatusEx after = GetMemoryStatus();
        Console.WriteLine();
        Console.WriteLine($"Memoria fisica disponible antes: {GetMegabytes(before.AvailablePhysical)} MB");
        Console.WriteLine($"Memoria fisica disponible despues: {GetMegabytes(after.AvailablePhysical)} MB");

        if (waitBeforeExit)
        {
            WaitBeforeExit();
        }
        return 0;
    }

    // Crea o elimina la tarea programada que limpia Standby cada diez minutos.
    private static int ConfigureStartup(bool install)
    {
        // Repite esta operacion con consentimiento UAC si el proceso no esta elevado.
        if (!IsAdministrator())
        {
            return RestartElevated(install ? "--install-startup" : "--remove-startup");
        }

        var startInfo = new ProcessStartInfo("schtasks.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        if (install)
        {
            // La tarea usa este mismo ejecutable y solo ejecuta el modo silencioso --clean.
            string executablePath = Environment.ProcessPath
                ?? throw new InvalidOperationException("No se pudo determinar la ruta del ejecutable.");
            string currentUser = WindowsIdentity.GetCurrent().Name;
            string taskAction = $"\"{executablePath}\" --clean";

            startInfo.ArgumentList.Add("/Create");
            startInfo.ArgumentList.Add("/TN");
            startInfo.ArgumentList.Add(StartupTaskName);
            startInfo.ArgumentList.Add("/TR");
            startInfo.ArgumentList.Add(taskAction);
            startInfo.ArgumentList.Add("/SC");
            startInfo.ArgumentList.Add("MINUTE");
            startInfo.ArgumentList.Add("/MO");
            startInfo.ArgumentList.Add("10");
            // Reemplaza una tarea existente creada con la configuracion anterior.
            startInfo.ArgumentList.Add("/F");
            startInfo.ArgumentList.Add("/RL");
            startInfo.ArgumentList.Add("HIGHEST");
            startInfo.ArgumentList.Add("/RU");
            startInfo.ArgumentList.Add(currentUser);
            // La tarea corre como este usuario con el nivel mas alto.
            startInfo.ArgumentList.Add("/IT");
        }
        else
        {
            startInfo.ArgumentList.Add("/Delete");
            startInfo.ArgumentList.Add("/TN");
            startInfo.ArgumentList.Add(StartupTaskName);
            startInfo.ArgumentList.Add("/F");
        }

        // Ejecuta schtasks.exe y captura su salida para informar errores de Windows.
        using Process process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("No se pudo iniciar el Programador de tareas de Windows.");
        string output = process.StandardOutput.ReadToEnd();
        string error = process.StandardError.ReadToEnd();
        process.WaitForExit();

        if (process.ExitCode == 0)
        {
            Console.WriteLine(install
                ? "Limpieza automatica configurada para ejecutarse cada diez minutos."
                : "Tarea automatica eliminada.");
            if (!string.IsNullOrWhiteSpace(output))
            {
                Console.WriteLine(output.Trim());
            }
            return 0;
        }

        Console.Error.WriteLine(install
            ? "No se pudo configurar la tarea de inicio."
            : "No se pudo eliminar la tarea de inicio.");
        if (!string.IsNullOrWhiteSpace(error))
        {
            Console.Error.WriteLine(error.Trim());
        }
        if (!string.IsNullOrWhiteSpace(output))
        {
            Console.Error.WriteLine(output.Trim());
        }
        return process.ExitCode;
    }

    // Reinicia la instalacion/desinstalacion con el cuadro de Control de cuentas de usuario.
    private static int RestartElevated(string argument)
    {
        string executablePath = Environment.ProcessPath
            ?? throw new InvalidOperationException("No se pudo determinar la ruta del ejecutable.");

        try
        {
            Process.Start(new ProcessStartInfo(executablePath, argument)
            {
                UseShellExecute = true,
                Verb = "runas"
            });
            return 0;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            Console.Error.WriteLine("Se cancelo la solicitud de permisos de administrador.");
            return 1;
        }
    }

    // Comprueba si el token actual pertenece al grupo Administradores.
    private static bool IsAdministrator()
    {
        return new WindowsPrincipal(WindowsIdentity.GetCurrent())
            .IsInRole(WindowsBuiltInRole.Administrator);
    }

    // Explica los argumentos validos cuando se recibe una opcion desconocida.
    private static int ShowUsage()
    {
        Console.WriteLine("Uso:");
        Console.WriteLine("  RamCleaner.exe                 Limpia ahora");
        Console.WriteLine("  RamCleaner.exe --install-startup  Configura la limpieza cada minuto");
        Console.WriteLine("  RamCleaner.exe --remove-startup   Quita la limpieza automatica");
        return 2;
    }

    // Lee las estadisticas globales de memoria mediante la API de Windows.
    private static MemoryStatusEx GetMemoryStatus()
    {
        var status = new MemoryStatusEx
        {
            Length = (uint)Marshal.SizeOf<MemoryStatusEx>()
        };
        GlobalMemoryStatusEx(ref status);
        return status;
    }

    // Convierte bytes a megabytes enteros para mostrarlos en consola.
    private static long GetMegabytes(ulong bytes)
    {
        return (long)(bytes / 1024 / 1024);
    }

    // Mantiene abierta la consola solo en ejecuciones interactivas, no en la tarea de inicio.
    private static void WaitBeforeExit()
    {
        if (Environment.UserInteractive && !Console.IsInputRedirected)
        {
            Console.WriteLine();
            Console.WriteLine("Presiona una tecla para salir...");
            Console.ReadKey(intercept: true);
        }
    }
}
