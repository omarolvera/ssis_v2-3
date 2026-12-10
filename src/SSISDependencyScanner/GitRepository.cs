using System.Diagnostics;

namespace SSISDependencyScanner;

public static class GitRepository
{
    public static string Prepare(string? repo, string? branch, string? workdir)
    {
        if (string.IsNullOrWhiteSpace(repo))
            throw new ArgumentException("A repository URL is required.");

        var path = Path.GetFullPath(workdir ?? Path.Combine(Environment.CurrentDirectory, "ssis-source"));
        if (!Directory.Exists(path) || !Directory.EnumerateFileSystemEntries(path).Any())
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            RunGit($"clone --branch \"{branch ?? "main"}\" --single-branch \"{repo}\" \"{path}\"", Environment.CurrentDirectory);
        }
        else
        {
            RunGit("fetch --all --prune", path);
            RunGit($"checkout \"{branch ?? "main"}\"", path);
            RunGit($"pull --ff-only origin \"{branch ?? "main"}\"", path);
        }
        return path;
    }

    private static void RunGit(string args, string cwd)
    {
        var psi = new ProcessStartInfo("git", args) { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start git.");
        var stdout = p.StandardOutput.ReadToEnd();
        var stderr = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException($"Git failed: {stderr}\n{stdout}");
    }
}
