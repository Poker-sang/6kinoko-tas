using System;
using System.IO;
using System.Text.Json;
using KinokoTAS.Core;

namespace KinokoTAS.App.Services;

internal sealed class EditorSettingsStore
{
    private EditorSettings? _lastSettings;

    public string DirectoryPath { get; }

    public bool IsReadOnly { get; }

    private string SettingsPath => Path.Combine(DirectoryPath, "settings.json");

    public EditorSettingsStore(string localApplicationData)
    {
        DirectoryPath = Path.Combine(localApplicationData, "6kinokoTAS");
        var legacy = Path.Combine(localApplicationData, "KinokoTAS");
        if (Directory.Exists(DirectoryPath) || !Directory.Exists(legacy))
            return;

        try
        {
            Migrate(legacy, DirectoryPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Another window may already have published the complete directory.
            if (Directory.Exists(DirectoryPath))
                return;

            DirectoryPath = legacy;
            IsReadOnly = true;
        }
    }

    public EditorSettings? Read()
    {
        try
        {
            _lastSettings = File.Exists(SettingsPath)
                ? JsonSerializer.Deserialize(File.ReadAllText(SettingsPath), SettingsJsonContext.Default.EditorSettings)
                : null;
            return _lastSettings;
        }
        catch
        {
            return null;
        }
    }

    public bool TryWrite(EditorSettings settings)
    {
        if (IsReadOnly)
            return false;

        // Starting playback in an unchanged window must not overwrite another window's preferences.
        if (settings == _lastSettings && File.Exists(SettingsPath))
            return true;

        try
        {
            Directory.CreateDirectory(DirectoryPath);
            AtomicFile.Write(SettingsPath,
                stream => JsonSerializer.Serialize(stream, settings, SettingsJsonContext.Default.EditorSettings));
            _lastSettings = settings;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void Migrate(string legacy, string current)
    {
        // The presence of the current directory marks migration complete, including after a restart.
        var staging = Directory.CreateDirectory($"{current}.{Guid.NewGuid():N}.tmp");
        try
        {
            foreach (var file in Directory.EnumerateFiles(legacy, "*", SearchOption.AllDirectories))
            {
                var destination = Path.Combine(staging.FullName, Path.GetRelativePath(legacy, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination);
            }

            Directory.Move(staging.FullName, current);
        }
        catch
        {
            // File.Copy preserves read-only attributes, which prevent deleting the abandoned copy on Windows.
            foreach (var file in staging.EnumerateFiles("*", SearchOption.AllDirectories))
                if (file.IsReadOnly)
                    file.IsReadOnly = false;

            staging.Delete(recursive: true);
            throw;
        }
    }
}
