using System.ComponentModel;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using KnowledgeMcp.Memory;
using KnowledgeMcp.Serialization;
using KnowledgeMcp.Storage;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace KnowledgeMcp.Mcp;

[McpServerResourceType]
public sealed class KnowledgeResources(KnowledgeRepository docsRepository, MemoryRepository memoryRepository)
{
    private static readonly JsonSerializerOptions ResourceJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = KnowledgeJsonContext.Default
    };

    [McpServerResource(UriTemplate = "knowledge://item/{id}", Name = "knowledge_item", MimeType = "text/markdown")]
    [Description("Read a knowledge document or ADR note markdown body by ID (capped at 32,000 chars).")]
    public async Task<ResourceContents> GetItemResource(
        [Description("Document ID (e.g. note:my-adr or URL-encoded ID)")] string id,
        CancellationToken ct = default)
    {
        var decodedId = Uri.UnescapeDataString(id);
        var doc = await docsRepository.GetByIdAsync(decodedId, ct);
        if (doc is null)
        {
            throw new McpException($"Document not found: {decodedId}");
        }

        var body = doc.BodyMd.Length <= KnowledgeTools.MaxItemBodyLength
            ? doc.BodyMd
            : string.Concat(
                doc.BodyMd.AsSpan(0, KnowledgeTools.MaxItemBodyLength),
                $"\n\n...[truncated: exceeded {KnowledgeTools.MaxItemBodyLength:N0} chars]");

        return new TextResourceContents
        {
            Uri = $"knowledge://item/{id}",
            MimeType = "text/markdown",
            Text = body
        };
    }

    [McpServerResource(UriTemplate = "knowledge://context/{project}", Name = "project_context", MimeType = "application/json")]
    [Description("Read the one-shot session context JSON (checkpoints, global preferences, handoffs, decisions, gotchas) for a project.")]
    public async Task<ResourceContents> GetProjectContextResource(
        [Description("Project slug (e.g. knowledge-mcp or global)")] string project,
        CancellationToken ct = default)
    {
        var decodedProject = Uri.UnescapeDataString(project);
        var context = await memoryRepository.GetProjectContextAsync(decodedProject, limitPerSection: 5, ct);
        var json = JsonSerializer.Serialize(context, ResourceJsonOptions);

        return new TextResourceContents
        {
            Uri = $"knowledge://context/{project}",
            MimeType = "application/json",
            Text = json
        };
    }
}
