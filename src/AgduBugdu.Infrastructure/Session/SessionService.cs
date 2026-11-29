using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using AgduBugdu.Core.Session;

namespace AgduBugdu.Infrastructure.Session;

public class SessionService : ISessionService
{
    private readonly string _sessionFilePath;
    private readonly string _swapDirectory;
    private readonly object _lock = new();

    public event EventHandler<WorkspaceSessionData>? SessionSaved;

    public SessionService(string? customFilePath = null)
    {
        if (!string.IsNullOrEmpty(customFilePath))
        {
            _sessionFilePath = customFilePath;
            string parentDir = Path.GetDirectoryName(customFilePath) ?? Environment.CurrentDirectory;
            _swapDirectory = Path.Combine(parentDir, "swap");
        }
        else
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string folder = Path.Combine(appData, "AgduBugdu");
            Directory.CreateDirectory(folder);
            _sessionFilePath = Path.Combine(folder, "session.json");
            _swapDirectory = Path.Combine(folder, "swap");
        }
    }

    public WorkspaceSessionData? LoadSession()
    {
        lock (_lock)
        {
            try
            {
                if (!File.Exists(_sessionFilePath))
                    return null;

                string json = File.ReadAllText(_sessionFilePath);
                return JsonSerializer.Deserialize<WorkspaceSessionData>(json, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                });
            }
            catch
            {
                return null;
            }
        }
    }

    public void SaveSession(WorkspaceSessionData session)
    {
        ArgumentNullException.ThrowIfNull(session);

        lock (_lock)
        {
            try
            {
                session.LastSavedUtc = DateTime.UtcNow;
                string dir = Path.GetDirectoryName(_sessionFilePath)!;
                if (!Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                string json = JsonSerializer.Serialize(session, new JsonSerializerOptions
                {
                    WriteIndented = true
                });

                // Atomic write via temporary file
                string tempFile = _sessionFilePath + ".tmp";
                File.WriteAllText(tempFile, json);
                File.Move(tempFile, _sessionFilePath, overwrite: true);

                SessionSaved?.Invoke(this, session);
            }
            catch
            {
                // Non-fatal if session cannot be saved
            }
        }
    }

    public string SaveSwapBuffer(string documentId, string content)
    {
        if (string.IsNullOrWhiteSpace(documentId))
            documentId = Guid.NewGuid().ToString("N");

        // Sanitize documentId to prevent path traversal
        string safeId = new string(documentId.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_').ToArray());
        if (string.IsNullOrEmpty(safeId))
            safeId = Guid.NewGuid().ToString("N");

        lock (_lock)
        {
            Directory.CreateDirectory(_swapDirectory);
            string swapPath = Path.Combine(_swapDirectory, $"{safeId}.swap");
            string tempPath = swapPath + ".tmp";
            File.WriteAllText(tempPath, content ?? string.Empty);
            File.Move(tempPath, swapPath, overwrite: true);
            return swapPath;
        }
    }

    public string? LoadSwapBuffer(string swapFilePath)
    {
        if (string.IsNullOrWhiteSpace(swapFilePath))
            return null;

        lock (_lock)
        {
            try
            {
                if (!File.Exists(swapFilePath))
                    return null;
                return File.ReadAllText(swapFilePath);
            }
            catch
            {
                return null;
            }
        }
    }

    public void DeleteSwapBuffer(string? swapFilePath)
    {
        if (string.IsNullOrWhiteSpace(swapFilePath))
            return;

        lock (_lock)
        {
            try
            {
                if (File.Exists(swapFilePath))
                {
                    File.Delete(swapFilePath);
                }
            }
            catch { }
        }
    }

    public void PruneOrphanedSwapBuffers(IEnumerable<string> activeSwapPaths)
    {
        lock (_lock)
        {
            try
            {
                if (!Directory.Exists(_swapDirectory))
                    return;

                var activeSet = new HashSet<string>(
                    activeSwapPaths.Where(p => !string.IsNullOrWhiteSpace(p)).Select(Path.GetFullPath),
                    StringComparer.OrdinalIgnoreCase);

                foreach (var file in Directory.GetFiles(_swapDirectory, "*.swap"))
                {
                    if (!activeSet.Contains(Path.GetFullPath(file)))
                    {
                        try { File.Delete(file); } catch { }
                    }
                }
            }
            catch { }
        }
    }

    public void ClearSession()
    {
        lock (_lock)
        {
            try
            {
                if (File.Exists(_sessionFilePath))
                {
                    File.Delete(_sessionFilePath);
                }
                if (Directory.Exists(_swapDirectory))
                {
                    Directory.Delete(_swapDirectory, recursive: true);
                }
            }
            catch { }
        }
    }
}
