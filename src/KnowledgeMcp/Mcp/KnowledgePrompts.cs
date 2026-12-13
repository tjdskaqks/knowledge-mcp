using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace KnowledgeMcp.Mcp;

[McpServerPromptType]
public sealed class KnowledgePrompts
{
    [McpServerPrompt(Name = "session_bootstrap")]
    [Description("Recall-first session startup workflow: restore checkpoints, decisions, and gotchas for a project before planning or editing.")]
    public static PromptMessage SessionBootstrap(
        [Description("Project slug (e.g. knowledge-mcp, my-api)")] string project)
    {
        var proj = string.IsNullOrWhiteSpace(project) ? "global" : project.Trim();
        return new PromptMessage
        {
            Role = Role.User,
            Content = new TextContentBlock
            {
                Text = $"""
                    Start work on project '{proj}' using a recall-first discipline:
                    1. Call `get_project_context(project="{proj}")` to restore active checkpoints, global preferences, active handoffs/todos, and project decisions/gotchas.
                    2. If any returned memory has `isStale: true`, inspect the paths in `relatedFiles` before trusting that fact and overwrite or supersede it once verified.
                    3. Before designing a subsystem, call `get_architecture_note(topic="...", detail="compact")` and fetch only needed sections via `get_item(id, section="...")`.
                    """
            }
        };
    }

    [McpServerPrompt(Name = "capture_decision")]
    [Description("Structured workflow to persist a verified architectural decision or gotcha with related_files freshness tracking.")]
    public static PromptMessage CaptureDecision(
        [Description("Project slug (e.g. knowledge-mcp)")] string project,
        [Description("Concise 1-2 sentence summary of the verified decision or gotcha")] string summary,
        [Description("Optional comma-separated file paths bound to this decision")] string? related_files = null)
    {
        var proj = string.IsNullOrWhiteSpace(project) ? "global" : project.Trim();
        var filesLine = string.IsNullOrWhiteSpace(related_files)
            ? "Include `related_files` (comma-separated paths) if this decision is bound to specific source files."
            : $"Pass `related_files=\"{related_files.Trim()}\"` so staleness is detected automatically when those files change.";

        return new PromptMessage
        {
            Role = Role.User,
            Content = new TextContentBlock
            {
                Text = $"""
                    Persist this durable engineering finding for project '{proj}' without creating duplicate noise:
                    Summary: {summary.Trim()}
                    1. If concise (<= 500 chars), call `remember(fact="...", category="decision"|"gotcha", project="{proj}")`. {filesLine}
                    2. If `remember` returns `similarExisting`, either confirm the auto-merge or pass `supersede_id` to archive the superseded decision into bitemporal history.
                    3. If the note requires long-form rationale or multiple sections, use `add_note(title, body_md, tags)` instead of `remember`.
                    """
            }
        };
    }
}
