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
                    Start work on project '{proj}' using a 3-layer recall-first discipline:
                    1. Layer 1 (Index): Call `get_project_context(project="{proj}")` to restore active checkpoints, global preferences, active handoffs/todos, and project decisions/gotchas.
                    2. Layer 2 (Timeline): If a recalled decision or gotcha needs chronological context, call `recall(query="", around_id="<mem_id>", limit=5)` to inspect surrounding memories before and after it.
                    3. Freshness: If any returned memory has `isStale: true`, inspect the paths in `relatedFiles` before trusting that fact and overwrite or supersede it once verified.
                    4. Layer 3 (Targeted Read): Before designing a subsystem, call `get_architecture_note(topic="...", detail="compact")` and fetch only what you need via `get_item(id, section="...")` or `get_item(id, query="...")`.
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

        var safeSummary = (summary ?? string.Empty).Trim();
        return new PromptMessage
        {
            Role = Role.User,
            Content = new TextContentBlock
            {
                Text = $"""
                    Persist this durable engineering finding for project '{proj}' without creating duplicate noise:
                    Summary: {safeSummary}
                    1. Evidence-only rule: persist ONLY facts verified by actual source files, executed tests, or command output — never speculative hypotheses, secrets, or invisible BiDi control characters.
                    2. If concise (<= 500 chars), call `remember(fact="...", category="decision"|"gotcha", project="{proj}")`. {filesLine}
                    3. If `remember` returns `similarExisting`, either confirm the auto-merge or pass `supersede_id` to archive the superseded decision into bitemporal history.
                    4. If the note requires long-form rationale or multiple sections, use `add_note(title, body_md, tags)` instead of `remember`.
                    """
            }
        };
    }

    [McpServerPrompt(Name = "lean_review")]
    [Description("Caller-aware minimal-diff and evidence-first code review workflow separating [PROVEN] findings from [HYPOTHESIS] suspicions.")]
    public static PromptMessage LeanReview(
        [Description("Project slug (e.g. knowledge-mcp)")] string project,
        [Description("Optional review scope (e.g. git diff HEAD~1, auth module, PR #42)")] string? scope = null)
    {
        var proj = string.IsNullOrWhiteSpace(project) ? "global" : project.Trim();
        var scopeLine = string.IsNullOrWhiteSpace(scope)
            ? "Review the current uncommitted changes and all callers they affect."
            : $"Scope: {scope.Trim()} (include every caller, test, fixture, and config the change reaches).";

        return new PromptMessage
        {
            Role = Role.User,
            Content = new TextContentBlock
            {
                Text = $"""
                    Perform a caller-aware, evidence-first review for project '{proj}':
                    {scopeLine}
                    1. Restore context first via `get_project_context(project="{proj}")` so review aligns with prior decisions and known gotchas.
                    2. Minimal-change check: flag speculative abstractions, unused options, or unnecessary new dependencies — while NEVER recommending cuts to trust-boundary validation, data-loss error handling, security, or accessibility.
                    3. Evidence discipline: label every finding `[PROVEN]` (verified by an executed test, reproducer, or compiler/runtime output) or `[HYPOTHESIS]` (static suspicion requiring runtime confirmation). Never report a bug or fix as confirmed without execution proof.
                    4. For each finding, state concisely: (a) what the code does, (b) what breaks, (c) the minimal root-cause fix across shared code, and (d) the impact if ignored.
                    5. End with 1-2 lines listing what was not checked and any residual risk.
                    """
            }
        };
    }
}
