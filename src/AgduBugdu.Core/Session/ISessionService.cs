using System;
using System.Collections.Generic;

namespace AgduBugdu.Core.Session;

public interface ISessionService
{
    event EventHandler<WorkspaceSessionData>? SessionSaved;
    WorkspaceSessionData? LoadSession();
    void SaveSession(WorkspaceSessionData session);
    void ClearSession();

    string SaveSwapBuffer(string documentId, string content);
    string? LoadSwapBuffer(string swapFilePath);
    void DeleteSwapBuffer(string? swapFilePath);
    void PruneOrphanedSwapBuffers(IEnumerable<string> activeSwapPaths);
}
