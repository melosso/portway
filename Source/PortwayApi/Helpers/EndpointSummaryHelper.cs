using Serilog;
using PortwayApi.Classes;
using PortwayApi.Classes.OpenApi;

namespace PortwayApi.Helpers;

public static class EndpointSummaryHelper
{
    /// <summary>
    /// Validates endpoint configuration for naming conflicts
    /// </summary>
    public static void ValidateAndLogDuplicateEndpoints(
        IReadOnlyDictionary<string, EndpointDefinition> sqlEndpoints,
        Dictionary<string, ProxyEndpointInfo> proxyEndpointMap,
        IReadOnlyDictionary<string, EndpointDefinition> webhookEndpoints,
        IReadOnlyDictionary<string, EndpointDefinition> fileEndpoints,
        IReadOnlyDictionary<string, EndpointDefinition> staticEndpoints)
    {
        // Use a registry that tracks endpoint identities to avoid dual-key false positives
        var endpointRegistry = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        // Only add primary endpoint keys to avoid dual-key conflicts
        AddUniqueEndpoints(endpointRegistry, sqlEndpoints, "SQL");
        AddUniqueEndpoints(endpointRegistry, proxyEndpointMap.ToDictionary(x => x.Key, x => x.Value), "Proxy", excludeComposite: true);
        AddUniqueEndpoints(endpointRegistry, proxyEndpointMap.ToDictionary(x => x.Key, x => x.Value), "Composite", onlyComposite: true);
        AddUniqueEndpoints(endpointRegistry, webhookEndpoints, "Webhook");
        AddUniqueEndpoints(endpointRegistry, fileEndpoints, "File");
        AddUniqueEndpoints(endpointRegistry, staticEndpoints, "Static");

        var conflicts = endpointRegistry.Where(e => e.Value.Count > 1).ToList();

        if (conflicts.Any())
        {
            Log.Warning("Configuration conflict: multiple endpoints share the same path. Please assign unique paths to guarantee consistent routing:");

            foreach (var conflict in conflicts.OrderBy(c => c.Key))
            {
                var activeType = GetActiveEndpointType(conflict.Value);
                var shadowedTypes = conflict.Value.Where(t => t != activeType);

                Log.Warning("🚧 Endpoint path '{Path}' defined in [{Types}] - {Active} active, {Shadowed} unreachable.",
                    conflict.Key,
                    string.Join(", ", conflict.Value),
                    activeType,
                    string.Join(", ", shadowedTypes));
            }

            Log.Information(" Note: Endpoints in different namespaces (e.g., 'CRM/Accounts' vs 'Finance/Accounts') do not conflict.");
        }
    }

    /// <summary>
    /// Logs a config ERROR when a declared $expand Target is not a registered SQL endpoint; the expand is refused at runtime too
    /// </summary>
    private static void ValidateRelationshipTargets(IReadOnlyDictionary<string, EndpointDefinition> sqlEndpoints)
    {
        foreach (var (name, definition) in sqlEndpoints)
        {
            if (definition.Relationships is not { Count: > 0 }) continue;

            foreach (var rel in definition.Relationships)
            {
                if (string.IsNullOrWhiteSpace(rel.Target)) continue;

                // Target-by-name: accept an exact key or a namespaced key ending in the plain name
                var resolved = sqlEndpoints.ContainsKey(rel.Target)
                    || sqlEndpoints.Keys.Any(k => k.EndsWith($"/{rel.Target}", StringComparison.OrdinalIgnoreCase));

                if (!resolved)
                    Log.Error("Endpoint {Endpoint} relationship '{Relationship}' targets '{Target}' which is not a registered SQL endpoint. $expand will be refused", name, rel.Name, rel.Target);
            }
        }
    }

    /// <summary>
    /// Adds endpoints to registry while filtering out dual-key duplicates from namespace backward compatibility
    /// </summary>
    private static void AddUniqueEndpoints(Dictionary<string, List<string>> registry, IReadOnlyDictionary<string, EndpointDefinition> endpoints, string type)
    {
        foreach (var kvp in endpoints)
        {
            var key = kvp.Key;

            // Skip the non-namespaced duplicate of a namespaced key
            if (!key.Contains('/'))
            {
                var namespacedVersion = endpoints.Keys.FirstOrDefault(k => k.Contains('/') && k.EndsWith($"/{key}"));
                if (namespacedVersion != null)
                {
                    // Backward-compatibility key; skip to avoid a false conflict
                    continue;
                }
            }

            if (!registry.ContainsKey(key))
                registry[key] = new List<string>();
            registry[key].Add(type);
        }
    }

    /// <summary>
    /// Adds proxy endpoints to registry with composite filtering
    /// </summary>
    private static void AddUniqueEndpoints(Dictionary<string, List<string>> registry, Dictionary<string, ProxyEndpointInfo> endpoints, string type, bool excludeComposite = false, bool onlyComposite = false)
    {
        foreach (var kvp in endpoints)
        {
            var key = kvp.Key;
            var endpoint = kvp.Value;

            // Apply composite filtering
            if (excludeComposite && endpoint.Type == "Composite") continue;
            if (onlyComposite && endpoint.Type != "Composite") continue;

            // Skip if this looks like a backward-compatibility duplicate
            if (!key.Contains('/'))
            {
                var namespacedVersion = endpoints.Keys.FirstOrDefault(k => k.Contains('/') && k.EndsWith($"/{key}"));
                if (namespacedVersion != null)
                {
                    continue;
                }
            }

            if (!registry.ContainsKey(key))
                registry[key] = new List<string>();
            registry[key].Add(type);
        }
    }

    private static string GetActiveEndpointType(List<string> types)
    {
        // Matches routing precedence in EndpointController.ParseEndpoint
        if (types.Contains("SQL")) return "SQL";
        if (types.Contains("Proxy")) return "Proxy";
        if (types.Contains("File")) return "File";
        if (types.Contains("Static")) return "Static";
        if (types.Contains("Composite")) return "Composite";
        if (types.Contains("Webhook")) return "Webhook";
        return types.First();
    }

    private sealed record SummarySection(string Title, List<(string Group, List<string> Items)> Groups)
    {
        public int Count => Groups.Sum(g => g.Items.Count);
    }

    public static void LogEndpointSummary(
        IReadOnlyDictionary<string, EndpointDefinition> sqlEndpoints,
        Dictionary<string, ProxyEndpointInfo> proxyEndpointMap,
        IReadOnlyDictionary<string, EndpointDefinition> webhookEndpoints,
        IReadOnlyDictionary<string, EndpointDefinition> fileEndpoints,
        IReadOnlyDictionary<string, EndpointDefinition> staticEndpoints)
    {
        ValidateAndLogDuplicateEndpoints(sqlEndpoints, proxyEndpointMap, webhookEndpoints, fileEndpoints, staticEndpoints);

        // Fail loudly at startup for unsafe table write configs; requests are refused at runtime too
        foreach (var (name, definition) in sqlEndpoints)
        {
            if (!definition.UsesTableWrites) continue;
            var configError = SqlTableWriteBuilder.ValidateConfig(definition);
            if (configError != null)
                Log.Error("Endpoint {Endpoint} has WriteMode Table but an unsafe configuration: {Error}. Writes will be refused", name, configError);
        }

        // Fail closed when an $expand relationship targets an endpoint that is not a registered SQL endpoint
        ValidateRelationshipTargets(sqlEndpoints);

        var documented = OpenApiEndpointCatalog.All().Select(e => e.Definition).ToList();
        foreach (var (key, setting) in new (string, Func<EndpointDefinition, string?>)[] { ("NamespaceDisplayName", e => e.NamespaceDisplayName), ("NamespaceDescription", e => e.NamespaceDescription) })
            foreach (var (ns, values) in OpenApiTags.NamespaceConflicts(documented, setting))
                Log.Warning("Namespace {Namespace} has conflicting {Setting} values {Values}; /docs uses {Value}. Set one value on every endpoint in the namespace", ns, key, values, values[0]);
        foreach (var first in documented.Where(e => e.HasNamespace).DistinctBy(e => e.EffectiveNamespace, StringComparer.OrdinalIgnoreCase))
            if (OpenApiTags.GroupTitleOwner(first, documented) is { } owner && string.Compare(first.EffectiveNamespace, owner, StringComparison.OrdinalIgnoreCase) < 0)
                Log.Warning("Namespaces {Namespace} and {Other} have the same /docs title; /docs titles both by their path. Set a NamespaceDisplayName that no other namespace uses", first.EffectiveNamespace, owner);

        var proxies = proxyEndpointMap.Where(e => e.Value.Type != "Composite").ToDictionary(e => e.Key, e => e.Value);
        var composites = proxyEndpointMap.Where(e => e.Value.Type == "Composite").ToDictionary(e => e.Key, e => e.Value);

        var sections = new List<SummarySection>();
        AddSection(sections, "SQL", sqlEndpoints, e => $"{e.Key}: {e.Value.DatabaseSchema}.{e.Value.DatabaseObjectName}", e => e.Value.Hidden);
        AddSection(sections, "Proxy", proxies, e => $"{e.Key}: {UrlRedaction.Redact(e.Value.Url)} [{string.Join(", ", e.Value.Methods)}]", e => e.Value.Hidden);
        AddSection(sections, "Composite", composites, e => $"{e.Key}: {UrlRedaction.Redact(e.Value.Url)} [{string.Join(", ", e.Value.Methods)}]", e => e.Value.Hidden);
        AddSection(sections, "Webhook", webhookEndpoints, e => $"{e.Key}: [{FormatWebhookIds(e.Value)}]", e => e.Value.Hidden);
        AddSection(sections, "File", fileEndpoints, e => $"{e.Key}{FormatBaseDir(e.Value)}", e => e.Value.Hidden);
        AddSection(sections, "Static", staticEndpoints, e => $"{e.Key} [{FormatContentType(e.Value)}]", e => e.Value.Hidden);

        Log.Information("Endpoint configuration: {Total} endpoints ({Counts})", sections.Sum(s => s.Count),
            string.Join(", ", sections.Select(s => $"{s.Title} {s.Count}")));

        // Rendered as one log event so sinks cannot interleave the tree with other startup lines
        if (Log.IsEnabled(Serilog.Events.LogEventLevel.Debug))
            Log.Debug("Endpoint tree:{Tree}", RenderTree(sections));
    }

    private static void AddSection<T>(List<SummarySection> sections, string title,
        IReadOnlyDictionary<string, T> endpoints, Func<KeyValuePair<string, T>, string> format,
        Func<KeyValuePair<string, T>, bool> isPrivate)
    {
        if (endpoints.Count == 0) return;

        var groups = new List<(string, List<string>)>();
        foreach (var (name, filter) in new (string, bool)[] { ("Public", false), ("Private", true) })
        {
            var items = endpoints.Where(e => isPrivate(e) == filter).OrderBy(e => e.Key)
                .Select(format).ToList();
            if (items.Count > 0) groups.Add((name, items));
        }
        sections.Add(new SummarySection(title, groups));
    }

    private static string RenderTree(List<SummarySection> sections)
    {
        var sb = new System.Text.StringBuilder();
        for (int s = 0; s < sections.Count; s++)
        {
            var section = sections[s];
            bool lastSection = s == sections.Count - 1;
            string pad = lastSection ? "   " : "│  ";
            sb.Append('\n').Append(lastSection ? "└─ " : "├─ ").Append($"{section.Title} ({section.Count})");

            for (int g = 0; g < section.Groups.Count; g++)
            {
                var (group, items) = section.Groups[g];
                bool lastGroup = g == section.Groups.Count - 1;
                string gpad = lastGroup ? "   " : "│  ";
                sb.Append('\n').Append(pad).Append(lastGroup ? "└─ " : "├─ ").Append($"{group} ({items.Count})");

                for (int i = 0; i < items.Count; i++)
                    sb.Append('\n').Append(pad).Append(gpad).Append(i == items.Count - 1 ? "└─ " : "├─ ").Append(items[i]);
            }
        }
        return sb.ToString();
    }

    private static string FormatWebhookIds(EndpointDefinition e) =>
        e.AllowedColumns is { Count: > 0 } ? string.Join(", ", e.AllowedColumns) : "All";

    private static string FormatBaseDir(EndpointDefinition e) =>
        e.Properties != null && e.Properties.TryGetValue("BaseDirectory", out var bd) && bd is string s && s.Length > 0
            ? $" [Base: {s}]" : "";

    private static string FormatContentType(EndpointDefinition e) =>
        e.Properties != null && e.Properties.TryGetValue("ContentType", out var ct) && ct is string s ? s : "unknown";

}