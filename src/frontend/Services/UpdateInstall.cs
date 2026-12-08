namespace Cleanup.Services;

/// <summary>File steps for replacing the running portable Cleanup.exe. Kept apart from the network code so they can be tested.</summary>
internal static class UpdateInstall
{
    private const string LeftoverSuffix = ".old";

    /// <summary>
    /// Puts <paramref name="replacement"/> where the running <paramref name="executable"/> is. Windows lets a running
    /// program be renamed but not overwritten, so the old file moves aside and is deleted on a later launch.
    /// If the copy fails, the original goes back, so a failed update never leaves cleanup missing.
    /// </summary>
    public static string ReplaceRunningExecutable(string executable, string replacement)
    {
        string aside = executable + LeftoverSuffix;
        if (File.Exists(aside))
        {
            // Still locked when the previous update's copy hasn't closed yet.
            try { File.Delete(aside); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { aside = $"{executable}.{Guid.NewGuid():N}{LeftoverSuffix}"; }
        }
        File.Move(executable, aside);
        try
        {
            File.Copy(replacement, executable);
        }
        catch
        {
            try { if (File.Exists(executable)) File.Delete(executable); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { /* The move back below reports the failure. */ }
            File.Move(aside, executable);
            throw;
        }
        return aside;
    }

    /// <summary>Deletes copies set aside by earlier updates. Returns false while one is still in use.</summary>
    public static bool RemoveLeftovers(string executable)
    {
        string? folder = Path.GetDirectoryName(executable);
        if (folder is null || !Directory.Exists(folder)) return true;
        bool clean = true;
        foreach (string leftover in Directory.EnumerateFiles(folder, Path.GetFileName(executable) + "*" + LeftoverSuffix))
        {
            try { File.Delete(leftover); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { clean = false; }
        }
        return clean;
    }
}
