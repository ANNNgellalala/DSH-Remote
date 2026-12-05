using DshRemote.Core;

namespace DshRemote.App.ViewModels;

/// <summary>
/// One choice in the session-list "where to create" picker: the Workspace's main checkout, or one managed
/// Worktree. The phone only offers Worktrees that the plugin itself would accept for a new Session
/// (active, not cleaned up, healthy), so a stale row cannot become a failed creation.
/// </summary>
public sealed class SessionTargetViewModel
{
    private SessionTargetViewModel(string? worktreeId, string title, string subtitle, string path)
    {
        WorktreeId = worktreeId;
        Title = title;
        Subtitle = subtitle;
        Path = path;
    }

    public static SessionTargetViewModel Main(string? workspacePath, string? mainBranch) =>
        new(
            null,
            "主目录",
            string.IsNullOrWhiteSpace(mainBranch) ? "Workspace 主目录" : $"主目录 · {mainBranch}",
            workspacePath ?? string.Empty);

    public static SessionTargetViewModel ForWorktree(DshWorktree worktree) =>
        new(
            worktree.WorktreeId,
            string.IsNullOrWhiteSpace(worktree.DisplayBranch) ? worktree.WorktreeId : worktree.DisplayBranch!,
            "工作树",
            worktree.Path);

    /// <summary><c>null</c> for the main checkout.</summary>
    public string? WorktreeId { get; }

    /// <summary>Branch for a Worktree, "主目录" for the main checkout.</summary>
    public string Title { get; }

    /// <summary>"工作树" / "主目录 · main".</summary>
    public string Subtitle { get; }

    public string Path { get; }

    public bool IsMain => WorktreeId is null;

    /// <summary>ComboBox label: branch names are more useful than the internal <c>wt_</c> id.</summary>
    public string DisplayText => IsMain ? "主目录" : Title;

    public string Tooltip => string.IsNullOrWhiteSpace(Path) ? DisplayText : $"{DisplayText}\n{Path}";

    public override string ToString() => DisplayText;
}
