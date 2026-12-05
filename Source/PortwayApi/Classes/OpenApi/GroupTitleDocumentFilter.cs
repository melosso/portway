namespace PortwayApi.Classes.OpenApi;

using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

/// <summary>
/// Titles every group tag no endpoint labelled with its last namespace segment, after all labels are declared so load order cannot pick the title. Sibling groups with the same title are titled by their path
/// </summary>
public sealed class GroupTitleDocumentFilter : IOpenApiDocumentTransformer
{
    public Task TransformAsync(OpenApiDocument document, OpenApiDocumentTransformerContext context, CancellationToken cancellationToken)
    {
        foreach (var tag in document.Tags ?? Enumerable.Empty<OpenApiTag>())
        {
            if (OpenApiTags.GroupPath(tag.Name) is { } path)
            {
                tag.Summary ??= OpenApiTags.Title(path);
            }
        }

        var groups = (document.Tags ?? Enumerable.Empty<OpenApiTag>()).Where(t => OpenApiTags.GroupPath(t.Name) is not null).ToList();
        foreach (var clash in groups.GroupBy(t => $"{t.Parent?.Name}\n{t.Summary}", StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
        {
            foreach (var tag in clash)
                tag.Summary = OpenApiTags.GroupPath(tag.Name);
        }

        return Task.CompletedTask;
    }
}
