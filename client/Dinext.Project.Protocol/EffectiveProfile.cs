using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Dinext.Project.Protocol;

public sealed class EffectiveProfile
{
    public string ProjectId { get; set; } = "";
    public string ProfileId { get; set; } = "";
    public int ProfileVersion { get; set; }
    public int TemplateVersion { get; set; }
    public string ProfileHash { get; set; } = "";
    public string RulesVersion { get; set; } = "";
    public ProfileDefinition Profile { get; set; } = null!;
    public IReadOnlyDictionary<string, CatalogSnapshot> Catalogs { get; set; } = new Dictionary<string, CatalogSnapshot>();
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ProfileDefinition
{
    public int SchemaVersion { get; set; }
    public ProfileTemplate Template { get; set; } = null!;
    public IReadOnlyList<ProfileMapping> Mappings { get; set; } = null!;
    public IReadOnlyList<ProfileRule> Rules { get; set; } = Array.Empty<ProfileRule>();
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AllowTaskDeletion { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AllowTaskCreation { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AllowTaskMove { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AllowAssignments { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AllowDurationChanges { get; set; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ProfileTemplate
{
    public string Id { get; set; } = "";
    public int Version { get; set; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ProfileMapping
{
    public string Key { get; set; } = "";
    public DinextField Source { get; set; } = null!;
    public ProjectColumn Target { get; set; } = null!;
    public string Direction { get; set; } = "";
    public JsonElement Transform { get; set; }

    [JsonIgnore]
    public string? CatalogAlias => Transform.ValueKind == JsonValueKind.Object &&
        Transform.TryGetProperty("catalog", out var catalog) && catalog.ValueKind == JsonValueKind.String
        ? catalog.GetString() : null;
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class DinextField
{
    public string Doctype { get; set; } = "";
    public string Field { get; set; } = "";
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ProjectColumn
{
    public string Entity { get; set; } = "";
    public string Field { get; set; } = "";
}
