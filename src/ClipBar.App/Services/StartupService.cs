using System.Text;
using Microsoft.Win32;

namespace ClipBar.App.Services;

public sealed class StartupService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "ClipBar";

    private readonly string? _executable;
    private readonly Func<object?> _readEntry;
    private readonly Func<object?, string?, bool> _tryWriteEntry;

    internal bool ProfileAvailable { get; }

    public StartupService(bool profileAvailable = true)
        : this(Environment.ProcessPath, ReadEntry, TryWriteEntry, profileAvailable) { }

    internal StartupService(string? executable, Func<object?> readEntry, Func<object?, string?, bool> tryWriteEntry,
        bool profileAvailable = true)
    {
        ProfileAvailable = profileAvailable;
        _executable = executable;
        _readEntry = readEntry;
        _tryWriteEntry = tryWriteEntry;
    }

    private static object? ReadEntry()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
        return key is null ? null : ReadEntry(key);
    }

    private static object? ReadEntry(RegistryKey key)
        => ReadEntry(key.GetValueNames(), () => key.GetValueKind(ValueName) == RegistryValueKind.String
            ? key.GetValue(ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames)
            : null);

    internal static object? ReadEntry(string[] names, Func<object?> readCommand)
    {
        if (!names.Contains(ValueName, StringComparer.OrdinalIgnoreCase))
            return names.Contains("Clipboard11", StringComparer.OrdinalIgnoreCase) ? string.Empty : null;
        return readCommand() ?? string.Empty;
    }

    private static bool TryWriteEntry(object? expected, string? command)
    {
        using var gate = new Mutex(false, @"Local\ClipBar.StartupEntry", out var acquired);
        if (!acquired) return false;
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
        if (!Equals(ReadEntry(key), expected)) return false;
        if (command is null)
            key.DeleteValue(ValueName, throwOnMissingValue: false);
        else
            key.SetValue(ValueName, command, RegistryValueKind.String);
        return true;
    }

    private bool Owns(object? entry, string? arguments)
    {
        if (entry is not string command || string.IsNullOrWhiteSpace(_executable)) return false;
        var expected = BuildCommand(_executable, arguments);
        command = command.Trim(' ', '\t');
        if (command.Equals(expected, StringComparison.OrdinalIgnoreCase)) return true;
        if (_executable.Any(char.IsWhiteSpace)) return false;
        var unquoted = _executable + expected[(_executable.Length + 2)..];
        return command.Equals(unquoted, StringComparison.OrdinalIgnoreCase);
    }

    internal bool? Reconcile(bool requested, string? arguments)
    {
        if (!ProfileAvailable || string.IsNullOrWhiteSpace(_executable)) return null;
        try
        {
            var entry = _readEntry();
            if (Owns(entry, arguments)) return true;
            if (!requested) return false;
            return entry is null && SetEnabled(true, arguments) ? true : null;
        }
        catch (Exception ex)
        {
            AppLog.Error("Read startup", ex);
            return null;
        }
    }

    internal bool CanEnable(string? arguments)
    {
        if (!ProfileAvailable || string.IsNullOrWhiteSpace(_executable)) return false;
        try
        {
            var entry = _readEntry();
            return entry is null || Owns(entry, arguments);
        }
        catch (Exception ex)
        {
            AppLog.Error("Check startup", ex);
            return false;
        }
    }

    public bool SetEnabled(bool enabled, string? arguments = null)
    {
        if (!ProfileAvailable || string.IsNullOrWhiteSpace(_executable)) return false;
        try
        {
            var entry = _readEntry();
            if (Owns(entry, arguments) == enabled) return true;
            if (enabled && entry is not null) return false;
            if (!_tryWriteEntry(entry, enabled ? BuildCommand(_executable, arguments) : null)) return false;
            return Owns(_readEntry(), arguments) == enabled;
        }
        catch (Exception ex)
        {
            AppLog.Error("Set startup", ex);
            return false;
        }
    }

    /// <summary>
    /// Builds the Run-entry command line. A custom data directory must survive the reboot:
    /// the entry used to name the bare executable, so a <c>--data-dir</c> profile silently
    /// started against the default store after a reboot (U-01).
    /// </summary>
    public static string BuildDataDirectoryArguments(string directory)
        => "--data-dir " + QuoteWindowsArgument(directory);

    private static string QuoteWindowsArgument(string value)
    {
        var result = new StringBuilder(value.Length + 2);
        result.Append('"');

        var backslashes = 0;
        foreach (var character in value)
        {
            if (character == '\\')
            {
                backslashes++;
                continue;
            }

            if (character == '"')
            {
                result.Append('\\', backslashes * 2 + 1);
                result.Append('"');
                backslashes = 0;
                continue;
            }

            result.Append('\\', backslashes);
            result.Append(character);
            backslashes = 0;
        }

        result.Append('\\', backslashes * 2);
        result.Append('"');
        return result.ToString();
    }

    public static string BuildCommand(string executable, string? arguments)
        => string.IsNullOrWhiteSpace(arguments)
            ? $"\"{executable}\""
            : $"\"{executable}\" {arguments.Trim()}";
}
