using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dinext.Project.Protocol;
using Xunit;

namespace Dinext.Project.Tests;

public sealed class ExchangeClientTests
{
    private const string WorkZoneVersion = "8ffb92ce5ddb728d779e6ec33e22b16175e24aad641215948105041f989934e4";
    private const string PublishedProfile = """
        {"message":{"projectId":"P / 001","profileId":"site-default","profileVersion":3,"templateVersion":1,
          "profileHash":"fb0a5eb737217b68297f7b918b588aa97bcdea1c3caac20398d8c5cbd8654687",
          "profile":{"schemaVersion":1,"template":{"id":"managed-plan","version":1},"mappings":[
            {"key":"task.zone","source":{"doctype":"Task","field":"custom_zone"},
             "target":{"entity":"Task","field":"pjTaskText12"},"direction":"both"}
          ]}}}
        """;

    [Fact]
    public async Task ResolvesTheEffectiveProfileAndItsPinnedVersion()
    {
        var handler = new Transport(_ => Reply(HttpStatusCode.OK, PublishedProfile));
        using var http = new HttpClient(handler);
        var client = new ExchangeClient(http, new Uri("https://dinext.example/tenant/"));

        var result = await client.GetEffectiveProfileAsync("P / 001", "managed-plan", "site-default");

        Assert.Equal("site-default", result.ProfileId);
        Assert.Equal(3, result.ProfileVersion);
        Assert.Equal(1, result.TemplateVersion);
        Assert.Equal(64, result.ProfileHash.Length);
        Assert.Equal("pjTaskText12", Assert.Single(result.Profile.Mappings).Target.Field);
        Assert.Equal("/tenant/api/method/dinext_msproject.api.profiles.resolve", handler.Uri?.AbsolutePath);
        Assert.Equal("?project_id=P%20%2F%20001&purpose=managed-plan&profile_id=site-default", handler.Uri?.Query);
    }

    [Fact]
    public async Task ResolvesVersionedLookupWithPublishedCatalog()
    {
        var published = PublishedProfileWithCatalog(WorkZoneVersion, """[{"id":"work-zone-1","code":"A"}]""");
        using var http = new HttpClient(new Transport(_ => Reply(HttpStatusCode.OK, published)));
        var client = new ExchangeClient(http, new Uri("https://dinext.example/"));

        var result = await client.GetEffectiveProfileAsync("P / 001", "managed-plan", "site-default");

        Assert.Equal(new string('a', 64), result.RulesVersion);
        Assert.Equal("work-zone-1", result.Catalogs["catalog.workZone"].Lookup("A", importToDinext: true));
    }

    [Theory]
    [MemberData(nameof(CatalogVersions))]
    public async Task AcceptsServerCatalogVersionForTheDecodedEntries(string testCase, string version, string entries)
    {
        var published = PublishedProfileWithCatalog(version, entries);
        using var http = new HttpClient(new Transport(_ => Reply(HttpStatusCode.OK, published)));
        var client = new ExchangeClient(http, new Uri("http://localhost:8000/"));

        var result = await client.GetEffectiveProfileAsync("P / 001", "managed-plan", "site-default");

        Assert.True(result.Catalogs["catalog.workZone"].Version == version, testCase);
    }

    public static IEnumerable<object[]> CatalogVersions()
    {
        using var vectors = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "profile-rule-vectors.json")));
        foreach (var item in vectors.RootElement.GetProperty("catalogVersions").EnumerateArray())
            yield return [item.GetProperty("case").GetString()!, item.GetProperty("version").GetString()!,
                item.GetProperty("entries").GetRawText()];
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectsCatalogEntriesThatDoNotMatchTheirVersion(bool managedSnapshot)
    {
        var changed = PublishedProfileWithCatalog(WorkZoneVersion, """[{"id":"work-zone-1","code":"B"}]""");
        var response = managedSnapshot ? ManagedSnapshotResponse(changed) : changed;
        using var http = new HttpClient(new Transport(_ => Reply(HttpStatusCode.OK, response)));
        var client = new ExchangeClient(http, new Uri("http://localhost:8000/"));

        var error = await Assert.ThrowsAsync<ExchangeException>(async () =>
        {
            if (managedSnapshot)
                await client.GetManagedSnapshotAsync("P / 001", ManagedPlanId, "site-default");
            else
                await client.GetEffectiveProfileAsync("P / 001", "managed-plan", "site-default");
        });

        Assert.Equal("invalid_profile_catalogs", error.Code);
    }

    [Fact]
    public async Task RejectsManagedCapabilityWithAnUnsupportedPublishedRuleVersion()
    {
        var published = PublishedProfile.Replace("\"profile\":", $"\"rulesVersion\":\"{new string('a', 64)}\",\"profile\":")
            .Replace("\"mappings\":[", """
                "rules":[{"id":"zone-values","field":"task.zone","operator":"oneOf","version":2,
                  "severity":"warning","parameters":{"values":["A"]}}],"mappings":[
                """);
        using var http = new HttpClient(new Transport(_ => Reply(HttpStatusCode.OK, ManagedSnapshotResponse(published))));
        var client = new ExchangeClient(http, new Uri("http://localhost:8000/"));

        var error = await Assert.ThrowsAsync<ExchangeException>(() =>
            client.GetManagedSnapshotAsync("P / 001", ManagedPlanId, "site-default"));

        Assert.Equal("profile_rule_unsupported", error.Code);
    }

    private static string PublishedProfileWithCatalog(string version, string entries) => PublishedProfile
        .Replace("\"direction\":\"both\"", """
            "direction":"both","transform":{"id":"lookupByCode","version":1,"catalog":"catalog.workZone"}
            """)
        .Replace("\"profile\":", $$"""
            "rulesVersion":"{{new string('a', 64)}}",
            "catalogs":{ "catalog.workZone": {"version":"{{version}}","entries":{{entries}} } },"profile":
            """);

    private static readonly Guid ManagedPlanId = Guid.Parse("0d2a54d8-bab5-4d7f-8ba1-58ef78f833f9");

    private static string ManagedSnapshotResponse(string published)
    {
        using var profile = JsonDocument.Parse(published);
        var effective = profile.RootElement.GetProperty("message").GetRawText();
        return """
            {"message":{"planId":"0d2a54d8-bab5-4d7f-8ba1-58ef78f833f9","siteId":"localhost",
              "userId":"reader@example.test","serverTime":"2026-12-03T08:00:00+00:00",
              "validFrom":"2026-12-03T08:00:00+00:00","validUntil":"2026-12-03T09:00:00+00:00",
              "canWriteProject":true,"editableTaskIds":["T-1"],
              "snapshot":{"schemaVersion":1,"projectId":"P / 001","revision":"r17","tasks":[
                {"taskId":"T-1","title":"Montage","version":"v1"},{"taskId":"T-2","title":"Inspection","version":"v2"}]},
              "effectiveProfile":PROFILE}}
            """.Replace("PROFILE", effective);
    }

    private const string ManagedTaskTypes = """
        {"field":"pjTaskText12","catalog":"catalog.workZone",
         "values":{"T-1":"work-zone-1","T-2":null},"editableTaskIds":["T-1"]}
        """;

    private static string ManagedWithTaskTypes(string taskTypes) =>
        ManagedSnapshotResponse(PublishedProfileWithCatalog(WorkZoneVersion, """[{"id":"work-zone-1","code":"A"}]""")
            .Replace("custom_zone", "type"))
        .Replace("\"effectiveProfile\":", $"\"taskTypes\":{taskTypes},\"effectiveProfile\":");

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ManagedDeletionReceiptConfirmsTheFrozenRequestAndTaskGeneration(bool wrongGeneration, bool oldRevision)
    {
        const string projectId = "P / 001";
        const string creation = "2026-12-03 08:00:00.123456";
        var batchId = Guid.NewGuid();
        var revision = new string('b', 64);
        var previewToken = new string('c', 64);
        var profile = PublishedProfile.Replace("\"mappings\":[", "\"allowTaskDeletion\":true,\"mappings\":[")
            .Replace("\"profile\":", $"\"rulesVersion\":\"{new string('a', 64)}\",\"profile\":");
        var payload = ManagedSnapshotResponse(profile).Replace("\"r17\"", $"\"{revision}\"");
        var transport = new Transport(_ => Reply(HttpStatusCode.OK, payload));
        using var http = new HttpClient(transport);
        var client = new ExchangeClient(http, new Uri("http://localhost:8000/"));
        var plan = await client.GetManagedSnapshotAsync(projectId, ManagedPlanId);

        payload = $$"""
            {"message":{"validUntil":1796289000,"previewToken":"{{previewToken}}",
              "deletion":{"taskId":"T-1","previousVersion":"v1","creation":"{{creation}}"} } }
            """;
        var frozen = await client.PrepareManagedTaskDeletionAsync(plan, "T-1", batchId);
        using var request = JsonDocument.Parse(transport.Body!);
        var intent = request.RootElement.GetProperty("intent");
        Assert.Equal("/api/method/dinext_msproject.api.managed_structure.preview_task_deletion", transport.Uri!.AbsolutePath);
        Assert.Equal(projectId, request.RootElement.GetProperty("project_id").GetString());
        Assert.Equal(ManagedPlanId, intent.GetProperty("planId").GetGuid());
        Assert.Equal(batchId, intent.GetProperty("batchId").GetGuid());
        Assert.Equal(revision, intent.GetProperty("baseRevision").GetString());
        Assert.Equal("v1", intent.GetProperty("expectedVersion").GetString());

        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(frozen))).ToLowerInvariant();
        var generation = wrongGeneration ? "2026-12-03 08:00:00.654321" : creation;
        var receiptRevision = oldRevision ? revision : new string('d', 64);
        payload = $$"""
            {"message":{"batchId":"{{batchId}}","revision":"{{receiptRevision}}","applied":1,
              "requestSha256":"{{digest}}","deletion":{"taskId":"T-1","previousVersion":"v1","creation":"{{generation}}"} } }
            """;
        if (wrongGeneration || oldRevision)
        {
            var error = await Assert.ThrowsAsync<ExchangeException>(() =>
                client.GetManagedTaskDeletionReceiptAsync(projectId, ManagedPlanId, batchId, frozen));
            Assert.Equal("deletion_receipt_mismatch", error.Code);
            return;
        }
        var result = await client.ApplyManagedTaskDeletionAsync(projectId, ManagedPlanId, batchId, frozen);
        Assert.Equal("/api/method/dinext_msproject.api.managed_structure.apply_task_deletion", transport.Uri!.AbsolutePath);
        using var confirmation = JsonDocument.Parse(transport.Body!);
        Assert.Equal(frozen, confirmation.RootElement.GetProperty("command").GetString());
        Assert.Equal(creation, result.Deletion!.Creation);
        Assert.Equal(digest, (await client.GetManagedTaskDeletionReceiptAsync(projectId, ManagedPlanId, batchId, frozen))
            ?.RequestSha256);
    }

    [Theory]
    [InlineData(17, true)]
    [InlineData(18, false)]
    public async Task ManagedCreationReceiptConfirmsTheNewTaskAndNativeUid(int receiptUid, bool accepted)
    {
        const string projectId = "P / 001";
        var batchId = Guid.NewGuid();
        var clientTaskId = Guid.NewGuid();
        var revision = new string('b', 64);
        var profile = PublishedProfile.Replace("\"mappings\":[", "\"allowTaskCreation\":true,\"mappings\":[")
            .Replace("\"profile\":", $"\"rulesVersion\":\"{new string('a', 64)}\",\"profile\":");
        var payload = ManagedSnapshotResponse(profile).Replace("\"r17\"", $"\"{revision}\"");
        var transport = new Transport(_ => Reply(HttpStatusCode.OK, payload));
        using var http = new HttpClient(transport);
        var client = new ExchangeClient(http, new Uri("http://localhost:8000/"));
        var plan = await client.GetManagedSnapshotAsync(projectId, ManagedPlanId);
        var token = new string('c', 64);
        payload = $$"""{"message":{"validUntil":1796289000,"previewToken":"{{token}}" } }""";

        var frozen = await client.PrepareManagedTaskCreationAsync(plan, 17, clientTaskId, "New managed leaf", batchId);
        using var request = JsonDocument.Parse(transport.Body!);
        var intent = request.RootElement.GetProperty("intent");
        Assert.Equal("/api/method/dinext_msproject.api.managed_creation.preview_task_creation", transport.Uri!.AbsolutePath);
        Assert.Equal(17, intent.GetProperty("taskUid").GetInt32());
        Assert.Equal(clientTaskId, intent.GetProperty("clientTaskId").GetGuid());
        Assert.Equal("New managed leaf", intent.GetProperty("title").GetString());
        Assert.Equal(plan.SiteId, intent.GetProperty("siteId").GetString());
        Assert.Equal(plan.UserId, intent.GetProperty("userId").GetString());

        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(frozen))).ToLowerInvariant();
        payload = $$"""
            {"message":{"batchId":"{{batchId}}","revision":"{{new string('d', 64)}}","applied":1,
              "requestSha256":"{{digest}}","createdTask":{"taskId":"T-3","version":"v1",
              "clientTaskId":"{{clientTaskId}}","taskUid":{{receiptUid}},"creation":"2026-12-05 08:00:00.123456"} } }
            """;
        if (!accepted)
        {
            var error = await Assert.ThrowsAsync<ExchangeException>(() =>
                client.GetManagedTaskCreationReceiptAsync(projectId, ManagedPlanId, batchId, frozen));
            Assert.Equal("creation_receipt_mismatch", error.Code);
            return;
        }
        var confirmed = await client.ApplyManagedTaskCreationAsync(projectId, ManagedPlanId, batchId, frozen);
        Assert.Equal("/api/method/dinext_msproject.api.managed_creation.apply_task_creation", transport.Uri!.AbsolutePath);
        using var confirmation = JsonDocument.Parse(transport.Body!);
        Assert.Equal(frozen, confirmation.RootElement.GetProperty("command").GetString());
        Assert.Equal("T-3", confirmed.CreatedTask!.TaskId);
        Assert.Equal("2026-12-05 08:00:00.123456", confirmed.CreatedTask.Creation);
    }

    [Theory]
    [InlineData(2097154, true)]
    [InlineData(2097155, false)]
    public async Task ManagedAssignmentReceiptConfirmsTheNativeIdsAndFrozenCommand(int receiptUid, bool accepted)
    {
        const string projectId = "P / 001";
        var batchId = Guid.NewGuid();
        var opId = Guid.NewGuid();
        var scheduleId = Guid.NewGuid();
        var newScheduleId = Guid.NewGuid();
        var revision = new string('b', 64);
        var profile = PublishedProfile.Replace("\"mappings\":[", "\"allowAssignments\":true,\"mappings\":[")
            .Replace("\"profile\":", $"\"rulesVersion\":\"{new string('a', 64)}\",\"profile\":");
        var payload = ManagedSnapshotResponse(profile).Replace("\"r17\"", $"\"{revision}\"");
        var transport = new Transport(_ => Reply(HttpStatusCode.OK, payload));
        using var http = new HttpClient(transport);
        var client = new ExchangeClient(http, new Uri("http://localhost:8000/"));
        var plan = await client.GetManagedSnapshotAsync(projectId, ManagedPlanId);
        var native = new NativeAssignment
        {
            UniqueId = 2097154, TaskUniqueId = 17, ResourceUniqueId = 1, Units = 4d / 7, WorkMinutes = 240,
        };
        var start = new DateTime(2030, 6, 10, 9, 0, 0);
        var finish = new DateTime(2030, 6, 10, 17, 0, 0);
        var frozen = ExchangeClient.PrepareManagedAssignment(plan, scheduleId, batchId, opId, "T-1", "Role", start, finish, native);
        using var request = JsonDocument.Parse(frozen);
        Assert.Equal(opId, request.RootElement.GetProperty("opId").GetGuid());
        Assert.Equal(scheduleId, request.RootElement.GetProperty("scheduleRevisionId").GetGuid());
        Assert.Equal(240, request.RootElement.GetProperty("assignment").GetProperty("workMinutes").GetInt32());

        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(frozen))).ToLowerInvariant();
        payload = $$"""
            {"message":{"batchId":"{{batchId}}","revision":"{{revision}}","applied":1,
              "requestSha256":"{{digest}}","scheduleRevisionId":"{{newScheduleId}}",
              "assignment":{"assignmentId":"A-1","version":"2030-06-10 18:00:00.123456","assignmentUid":{{receiptUid}},
                "taskUid":17,"resourceUid":1,"start":"2030-06-10T09:00:00","finish":"2030-06-10T17:00:00",
                "dateFrom":"2030-06-10","dateTo":"2030-06-10","workMinutes":240} } }
            """;
        if (!accepted)
        {
            var error = await Assert.ThrowsAsync<ExchangeException>(() =>
                client.GetManagedAssignmentReceiptAsync(projectId, ManagedPlanId, batchId, frozen));
            Assert.Equal("assignment_receipt_mismatch", error.Code);
            return;
        }
        var confirmed = await client.ApplyManagedAssignmentAsync(projectId, ManagedPlanId, batchId, frozen);
        Assert.Equal("/api/method/dinext_msproject.api.managed_assignment.apply_assignment", transport.Uri!.AbsolutePath);
        using var sent = JsonDocument.Parse(transport.Body!);
        Assert.Equal(frozen, sent.RootElement.GetProperty("command").GetString());
        Assert.Equal("A-1", confirmed.Assignment!.AssignmentId);
        Assert.Equal(newScheduleId, (await client.GetManagedAssignmentReceiptAsync(projectId, ManagedPlanId, batchId, frozen))
            ?.ScheduleRevisionId);
        payload = """
            {"message":{"days":[{"date":"2030-06-10","capacityHours":8,"assignedHours":10,"excessHours":2}]}}
            """;
        var capacity = await client.GetAssignmentCapacityAsync(confirmed.Assignment.AssignmentId);
        Assert.Equal("/api/method/dinext_msproject.api.assignment_capacity.daily_warning", transport.Uri!.AbsolutePath);
        Assert.Equal("?assignment_id=A-1", transport.Uri.Query);
        Assert.Equal(2d, Assert.Single(capacity.Days).ExcessHours);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AssignmentChoicesBelongToTheManagedSnapshot(bool stale, bool missingResourceBinding)
    {
        const string projectId = "P / 001";
        var revision = new string('b', 64);
        var scheduleId = Guid.NewGuid();
        var published = PublishedProfile.Replace("\"mappings\":[", "\"allowAssignments\":true,\"mappings\":[")
            .Replace("\"profile\":", $"\"rulesVersion\":\"{new string('a', 64)}\",\"profile\":");
        var payload = ManagedSnapshotResponse(published).Replace("\"r17\"", $"\"{revision}\"");
        using var profileJson = JsonDocument.Parse(published);
        var profileHash = profileJson.RootElement.GetProperty("message").GetProperty("profileHash").GetString();
        payload = payload.Replace("\"canWriteProject\":true", $$"""
            "canWriteProject":true,"assignmentOptions":[
              {"taskId":"T-1","taskUid":17,"start":"2030-06-10T09:00:00","finish":"2030-06-10T17:00:00",
               "scheduleRevisionId":"{{scheduleId}}","baseRevision":"{{(stale ? new string('c', 64) : revision)}}",
               "profileHash":"{{profileHash}}","choices":[{"resourceUid":3,"resourceName":"Engineer","roleId":"Role",
                 "resourceBinding":"{{(missingResourceBinding ? "" : new string('e', 64))}}"}]}
            ]
            """);
        var transport = new Transport(_ => Reply(HttpStatusCode.OK, payload));
        using var http = new HttpClient(transport);
        var client = new ExchangeClient(http, new Uri("http://localhost:8000/"));

        if (stale || missingResourceBinding)
        {
            var error = await Assert.ThrowsAsync<ExchangeException>(() =>
                client.GetManagedSnapshotAsync(projectId, ManagedPlanId, includeAssignmentOptions: true));
            Assert.Equal("invalid_managed_snapshot", error.Code);
            return;
        }
        var snapshot = await client.GetManagedSnapshotAsync(projectId, ManagedPlanId, includeAssignmentOptions: true);
        Assert.Contains("include_assignment_options=true", transport.Uri!.Query);
        var options = Assert.Single(snapshot.AssignmentOptions!);
        Assert.Equal(scheduleId, options.ScheduleRevisionId);
        var choice = Assert.Single(options.Choices);
        Assert.Equal(3, choice.ResourceUid);
        Assert.Equal(new string('e', 64), choice.ResourceBinding);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public async Task AssignmentConflictPreviewBelongsToTheFrozenPair(int currentResourceUid, bool keepCurrent)
    {
        const string projectId = "P / 001";
        var batchId = Guid.NewGuid();
        var scheduleId = Guid.NewGuid();
        var currentScheduleId = Guid.NewGuid();
        var revision = new string('b', 64);
        var profile = PublishedProfile.Replace("\"mappings\":[", "\"allowAssignments\":true,\"mappings\":[")
            .Replace("\"profile\":", $"\"rulesVersion\":\"{new string('a', 64)}\",\"profile\":");
        var payload = ManagedSnapshotResponse(profile).Replace("\"r17\"", $"\"{revision}\"");
        var transport = new Transport(_ => Reply(HttpStatusCode.OK, payload));
        using var http = new HttpClient(transport);
        var client = new ExchangeClient(http, new Uri("http://localhost:8000/"));
        var plan = await client.GetManagedSnapshotAsync(projectId, ManagedPlanId);
        var native = new NativeAssignment { UniqueId = 23, TaskUniqueId = 17, ResourceUniqueId = 1, Units = 0.25, WorkMinutes = 120 };
        var start = new DateTime(2030, 6, 10, 9, 0, 0);
        var finish = new DateTime(2030, 6, 10, 17, 0, 0);
        var command = ExchangeClient.PrepareManagedAssignment(plan, scheduleId, batchId, Guid.NewGuid(), "T-1", "Role",
            start, finish, native, new string('d', 64));
        payload = $$"""
            {"message":{"batchId":"{{batchId}}","taskId":"T-1","taskUid":17,"resourceUid":1,
              "originalScheduleRevisionId":"{{scheduleId}}","currentScheduleRevisionId":"{{currentScheduleId}}",
              "currentRevision":"{{revision}}","originalWorkMinutes":null,"localWorkMinutes":120,
              "currentAssignment":{"assignmentId":"A-1","version":"2030-06-10 18:00:00.123456","assignmentUid":23,
                "taskUid":17,"resourceUid":{{currentResourceUid}},"start":"2030-06-10T09:00:00","finish":"2030-06-10T17:00:00",
                "dateFrom":"2030-06-10","dateTo":"2030-06-10","workMinutes":180},"canUseCurrent":true,"canUseLocal":true } }
            """;

        if (currentResourceUid != native.ResourceUniqueId)
        {
            var error = await Assert.ThrowsAsync<ExchangeException>(() =>
                client.GetAssignmentConflictAsync(projectId, ManagedPlanId, batchId, command));
            Assert.Equal("invalid_assignment_conflict", error.Code);
            return;
        }
        var preview = await client.GetAssignmentConflictAsync(projectId, ManagedPlanId, batchId, command);
        Assert.Equal("/api/method/dinext_msproject.api.managed_assignment.assignment_conflict", transport.Uri!.AbsolutePath);
        using var sent = JsonDocument.Parse(transport.Body!);
        Assert.Equal(command, sent.RootElement.GetProperty("command").GetString());
        Assert.Null(preview.OriginalWorkMinutes);
        Assert.Equal(120, preview.LocalWorkMinutes);
        Assert.Equal(180, preview.CurrentAssignment?.WorkMinutes);
        Assert.True(preview.CanUseLocal);

        var resolutionBatch = Guid.NewGuid();
        var chosen = new NativeAssignment
        {
            UniqueId = native.UniqueId, TaskUniqueId = native.TaskUniqueId, ResourceUniqueId = native.ResourceUniqueId,
            Units = keepCurrent ? 0.375 : 0.25, WorkMinutes = keepCurrent ? 180 : 120,
        };
        var resolved = ExchangeClient.PrepareManagedAssignmentResolution(plan, preview, command, resolutionBatch,
            Guid.NewGuid(), keepCurrent, chosen);
        using var resolutionJson = JsonDocument.Parse(resolved);
        Assert.Equal(scheduleId, resolutionJson.RootElement.GetProperty("scheduleRevisionId").GetGuid());
        var pinned = resolutionJson.RootElement.GetProperty("resolution");
        Assert.Equal(currentScheduleId, pinned.GetProperty("scheduleRevisionId").GetGuid());
        Assert.Equal(keepCurrent, pinned.GetProperty("keepCurrent").GetBoolean());
        Assert.Equal(preview.CurrentAssignment!.Version, pinned.GetProperty("expectedVersion").GetString());

        var installedVersion = keepCurrent ? preview.CurrentAssignment.Version : "2030-06-10 18:01:00.123456";
        var installedSchedule = keepCurrent ? currentScheduleId : Guid.NewGuid();
        payload = JsonSerializer.Serialize(new
        {
            message = new
            {
                batchId = resolutionBatch, revision, applied = 1, scheduleRevisionId = installedSchedule,
                requestSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(resolved))).ToLowerInvariant(),
                assignment = new
                {
                    assignmentId = "A-1", version = installedVersion, assignmentUid = 23, taskUid = 17, resourceUid = 1,
                    start = "2030-06-10T09:00:00", finish = "2030-06-10T17:00:00", dateFrom = "2030-06-10",
                    dateTo = "2030-06-10", workMinutes = chosen.WorkMinutes,
                },
            },
        });
        var receipt = await client.ApplyManagedAssignmentAsync(projectId, ManagedPlanId, resolutionBatch, resolved);
        Assert.Equal(chosen.WorkMinutes, receipt.Assignment?.WorkMinutes);
        Assert.Equal(installedSchedule, receipt.ScheduleRevisionId);
    }

    [Fact]
    public async Task ReadsTheBoundTaskTypeSlotAndItsIndependentGrant()
    {
        using var http = new HttpClient(new Transport(_ => Reply(HttpStatusCode.OK, ManagedWithTaskTypes(ManagedTaskTypes))));
        var client = new ExchangeClient(http, new Uri("http://localhost:8000/"));

        var snapshot = await client.GetManagedSnapshotAsync("P / 001", ManagedPlanId, "site-default");

        Assert.NotNull(snapshot.TaskTypes);
        Assert.Equal("pjTaskText12", snapshot.TaskTypes.Field);
        Assert.Equal("work-zone-1", snapshot.TaskTypes.Values["T-1"]);
        Assert.Null(snapshot.TaskTypes.Values["T-2"]);
        Assert.Equal("T-1", Assert.Single(snapshot.TaskTypes.EditableTaskIds));
    }

    [Theory]
    [InlineData("pjTaskText12", "pjTaskText8")]
    [InlineData("catalog.workZone", "catalog.notPublished")]
    [InlineData("\"T-2\":null", "\"hidden-task\":null")]
    [InlineData("work-zone-1", "unlisted-id")]
    [InlineData("[\"T-1\"]", "[\"T-1\",\"T-1\"]")]
    [InlineData("[\"T-1\"]", "[\"hidden-task\"]")]
    public async Task RejectsTaskTypeDataOutsideThePinnedProfileAndTaskScope(string before, string after)
    {
        var response = ManagedWithTaskTypes(ManagedTaskTypes.Replace(before, after));
        using var http = new HttpClient(new Transport(_ => Reply(HttpStatusCode.OK, response)));
        var client = new ExchangeClient(http, new Uri("http://localhost:8000/"));

        var error = await Assert.ThrowsAsync<ExchangeException>(() =>
            client.GetManagedSnapshotAsync("P / 001", ManagedPlanId, "site-default"));

        Assert.Equal("invalid_managed_snapshot", error.Code);
    }

    [Theory]
    [InlineData("\"schemaVersion\":1", "\"schemaVersion\":2", "profile_schema_unsupported")]
    [InlineData("\"templateVersion\":1", "\"templateVersion\":2", "profile_template_unsupported")]
    [InlineData("\"direction\":\"both\"", "\"direction\":\"both\",\"transform\":{\"id\":\"lookupByCode\",\"version\":1}",
        "profile_transform_unsupported")]
    [InlineData("\"direction\":\"both\"", "\"direction\":\"unknown\"", "invalid_profile")]
    [InlineData("pjTaskText12", "pjTaskText31", "invalid_profile")]
    [InlineData("P / 001", "P-009", "invalid_profile")]
    [InlineData("site-default", "other-profile", "invalid_profile")]
    public async Task RejectsIncompatibleOrMisboundProfiles(string before, string after, string code)
    {
        using var http = new HttpClient(new Transport(_ => Reply(HttpStatusCode.OK, PublishedProfile.Replace(before, after))));
        var client = new ExchangeClient(http, new Uri("https://dinext.example/"));

        var error = await Assert.ThrowsAsync<ExchangeException>(() =>
            client.GetEffectiveProfileAsync("P / 001", "managed-plan", "site-default"));

        Assert.Equal(code, error.Code);
    }

    [Fact]
    public async Task SnapshotPreservesCyrillicAndEncodesProjectIdentifier()
    {
        var handler = new Transport(_ => Reply(HttpStatusCode.OK, """
            {"message":{"schemaVersion":1,"projectId":"P / 001","revision":"revision-17","tasks":[
              {"taskId":"T-1","title":"Монтаж","version":"v1"}
            ]}}
            """));
        using var http = new HttpClient(handler);
        var client = new ExchangeClient(http, new Uri("https://dinext.example/"));

        var snapshot = await client.GetSnapshotAsync("P / 001");

        Assert.Equal("Монтаж", Assert.Single(snapshot.Tasks).Title);
        Assert.Equal("revision-17", snapshot.Revision);
        Assert.Equal("?project_id=P%20%2F%20001", handler.Uri?.Query);
    }

    [Fact]
    public async Task ReadsADinextSnapshotForTheBoundPlanOnLocalhost()
    {
        var plan = ManagedPlanId;
        var published = PublishedProfile.Replace("\"profile\":", $"\"rulesVersion\":\"{new string('a', 64)}\",\"profile\":");
        var response = ManagedSnapshotResponse(published);
        var handler = new Transport(_ => Reply(HttpStatusCode.OK, response));
        using var http = new HttpClient(handler);
        var client = new ExchangeClient(http, new Uri("http://localhost:8000/"));

        var snapshot = await client.GetManagedSnapshotAsync("P / 001", plan, "site-default");

        Assert.Equal("r17", snapshot.Snapshot.Revision);
        Assert.Equal(3, snapshot.EffectiveProfile.ProfileVersion);
        Assert.Equal("reader@example.test", snapshot.UserId);
        Assert.Equal("T-1", Assert.Single(snapshot.EditableTaskIds!));
        Assert.Equal(TimeSpan.FromHours(1), snapshot.ValidUntil - snapshot.ServerTime);
        Assert.Equal("/api/method/dinext_msproject.api.managed.plan_snapshot", handler.Uri?.AbsolutePath);
        var error = await Assert.ThrowsAsync<ExchangeException>(() => client.GetManagedSnapshotAsync("P / 001",
            Guid.NewGuid()));
        Assert.Equal("invalid_managed_snapshot", error.Code);

        foreach (var invalid in new string[]?[] { null, ["OTHER"], ["T-1", "T-1"] })
        {
            snapshot.EditableTaskIds = invalid;
            Assert.Equal("invalid_managed_snapshot", Assert.Throws<ExchangeException>(() =>
                ExchangeClient.ValidateManagedSnapshot(snapshot, "P / 001", plan)).Code);
        }
        snapshot.CanWriteProject = false;
        snapshot.EditableTaskIds = ["T-1"];
        Assert.Throws<ExchangeException>(() => ExchangeClient.ValidateManagedSnapshot(snapshot, "P / 001", plan));
        snapshot.EditableTaskIds = [];
        Assert.Same(snapshot, ExchangeClient.ValidateManagedSnapshot(snapshot, "P / 001", plan));
    }

    [Fact]
    public async Task BindsAndChecksTheExistingPlanUnderTheSameProject()
    {
        var plan = Guid.Parse("0d2a54d8-bab5-4d7f-8ba1-58ef78f833f9");
        var handler = new Transport(_ => Reply(HttpStatusCode.OK, """
            {"message":{"projectId":"P-1","planId":"0d2a54d8-bab5-4d7f-8ba1-58ef78f833f9"}}
            """));
        using var http = new HttpClient(handler);
        var client = new ExchangeClient(http, new Uri("https://dinext.example/"));

        var binding = await client.BindPlanAsync("P-1", plan);

        Assert.Equal(plan, binding.PlanId);
        Assert.Equal(HttpMethod.Post, handler.Method);
        Assert.Equal("/api/method/dinext_msproject.api.managed.bind", handler.Uri?.AbsolutePath);
        using var request = JsonDocument.Parse(handler.Body!);
        Assert.Equal(plan, request.RootElement.GetProperty("plan_id").GetGuid());
    }

    [Fact]
    public async Task ChecksTheFrozenPlanIdentityWithoutResolvingItsProfile()
    {
        var plan = Guid.Parse("0d2a54d8-bab5-4d7f-8ba1-58ef78f833f9");
        var handler = new Transport(_ => Reply(HttpStatusCode.OK, """
            {"message":{"projectId":"P-1","planId":"0d2a54d8-bab5-4d7f-8ba1-58ef78f833f9",
            "siteId":"localhost","userId":"manager@example.test"}}
            """));
        using var http = new HttpClient(handler);
        var client = new ExchangeClient(http, new Uri("https://dinext.example/"));

        await client.VerifyManagedIdentityAsync("P-1", plan, "localhost", "manager@example.test");
        Assert.Equal(HttpMethod.Get, handler.Method);
        Assert.Equal("/api/method/dinext_msproject.api.managed.identity", handler.Uri?.AbsolutePath);
        Assert.Contains("plan_id=" + plan.ToString("D"), handler.Uri!.Query);
        Assert.DoesNotContain("profile", handler.Uri.Query);
        Assert.Equal("plan_identity_mismatch", (await Assert.ThrowsAsync<ExchangeException>(() =>
            client.VerifyManagedIdentityAsync("P-1", plan, "localhost", "other@example.test"))).Code);
    }

    [Fact]
    public async Task SendsTheFrozenManagedBatchVerbatimAndLooksUpItsScopedReceipt()
    {
        var plan = Guid.NewGuid();
        var batchId = Guid.NewGuid();
        var operationId = Guid.NewGuid();
        var published = PublishedProfile.Replace("\"profile\":", $"\"rulesVersion\":\"{new string('a', 64)}\",\"profile\":");
        using var profile = JsonDocument.Parse(published);
        var snapshot = new ManagedPlanSnapshot
        {
            PlanId = plan, SiteId = "localhost", UserId = "manager@example.test",
            Snapshot = new ProjectSnapshot { Revision = "r1" },
            EffectiveProfile = profile.RootElement.GetProperty("message").Deserialize<EffectiveProfile>(
                new JsonSerializerOptions(JsonSerializerDefaults.Web))!,
        };
        var frozen = ExchangeClient.PrepareManagedTitleBatch(snapshot,
            new TitleBatch(batchId, "r1", new[] { new RenameTask(operationId, "T-1", "v3", "Монтаж") }));
        using var request = JsonDocument.Parse(frozen);
        Assert.Equal("manager@example.test", request.RootElement.GetProperty("userId").GetString());
        Assert.Equal(new string('a', 64), request.RootElement.GetProperty("rulesVersion").GetString());
        Assert.Equal(3, request.RootElement.GetProperty("profileVersion").GetInt32());
        Assert.Equal(operationId, request.RootElement.GetProperty("operations")[0].GetProperty("opId").GetGuid());

        var sameBytes = frozen.Insert(1, "\n  ");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sameBytes))).ToLowerInvariant();
        var handler = new Transport(_ => Reply(HttpStatusCode.OK,
            $$"""{"message":{"batchId":"{{batchId:D}}","revision":"r2","applied":1,"requestSha256":"{{hash}}"} }"""));
        using var http = new HttpClient(handler);
        var client = new ExchangeClient(http, new Uri("http://localhost:8000/"));
        var receipt = await client.ApplyManagedAsync("P / 001", plan, batchId, sameBytes);

        Assert.Equal(batchId, receipt.BatchId);
        Assert.Equal("/api/method/dinext_msproject.api.managed.apply_batch", handler.Uri?.AbsolutePath);
        using var envelope = JsonDocument.Parse(handler.Body!);
        Assert.Equal("P / 001", envelope.RootElement.GetProperty("project_id").GetString());
        Assert.Equal(sameBytes, envelope.RootElement.GetProperty("batch").GetString());
        await Assert.ThrowsAsync<ArgumentException>(() => client.ApplyManagedAsync("P / 001", Guid.NewGuid(),
            batchId, sameBytes));

        var recovered = await client.GetManagedReceiptAsync("P / 001", plan, batchId, sameBytes);
        Assert.Equal(receipt.Revision, recovered?.Revision);
        Assert.Equal("/api/method/dinext_msproject.api.managed.receipt", handler.Uri?.AbsolutePath);
        Assert.Equal($"?project_id=P%20%2F%20001&plan_id={plan:D}&batch_id={batchId:D}", handler.Uri?.Query);
        var mismatched = await Assert.ThrowsAsync<ExchangeException>(() =>
            client.GetManagedReceiptAsync("P / 001", plan, batchId, frozen));
        Assert.Equal("receipt_payload_mismatch", mismatched.Code);
    }

    [Fact]
    public async Task UnknownSnapshotVersionFailsBeforeUse()
    {
        using var http = new HttpClient(new Transport(_ => Reply(HttpStatusCode.OK,
            """{"message":{"schemaVersion":2,"projectId":"P-1","revision":"A","tasks":[]}}""")));
        var client = new ExchangeClient(http, new Uri("https://dinext.example/"));

        var error = await Assert.ThrowsAsync<ExchangeException>(() => client.GetSnapshotAsync("P-1"));

        Assert.Equal("schema_unsupported", error.Code);
    }

    [Fact]
    public async Task MismatchedSnapshotProjectIsRejected()
    {
        using var http = new HttpClient(new Transport(_ => Reply(HttpStatusCode.OK,
            """{"message":{"schemaVersion":1,"projectId":"P-2","revision":"A","tasks":[]}}""")));
        var client = new ExchangeClient(http, new Uri("https://dinext.example/"));

        var error = await Assert.ThrowsAsync<ExchangeException>(() => client.GetSnapshotAsync("P-1"));

        Assert.Equal("invalid_snapshot", error.Code);
    }

    [Fact]
    public async Task ApplyUsesVersionsAndOriginalIdsAndReturnsServerReceipt()
    {
        var batchId = Guid.Parse("00000000-0000-0000-0000-000000000003");
        var operationId = Guid.Parse("00000000-0000-0000-0000-000000000005");
        var handler = new Transport(_ => Reply(HttpStatusCode.OK, """
            {"message":{"batchId":"00000000-0000-0000-0000-000000000003","revision":"r2","applied":1}}
            """));
        using var http = new HttpClient(handler);
        var client = new ExchangeClient(http, new Uri("https://dinext.example/"));

        var receipt = await client.ApplyAsync("P-1",
            new TitleBatch(batchId, "r1", new[] { new RenameTask(operationId, "T-1", "v3", "Монтаж") }));

        Assert.Equal(HttpMethod.Post, handler.Method);
        using var request = JsonDocument.Parse(handler.Body!);
        var payload = request.RootElement.GetProperty("batch");
        Assert.Equal(batchId, payload.GetProperty("batchId").GetGuid());
        Assert.Equal("r1", payload.GetProperty("baseRevision").GetString());
        var edit = payload.GetProperty("operations")[0];
        Assert.Equal(operationId, edit.GetProperty("opId").GetGuid());
        Assert.Equal("v3", edit.GetProperty("expectedVersion").GetString());
        Assert.Equal("Монтаж", edit.GetProperty("title").GetString());
        Assert.Equal("r2", receipt.Revision);
    }

    [Fact]
    public async Task ConflictIsNotInterpretedAsAnEmptySuccessfulSnapshot()
    {
        using var http = new HttpClient(new Transport(_ => Reply(HttpStatusCode.Conflict,
            """{"message":{"code":"stale_revision"}}""")));
        var client = new ExchangeClient(http, new Uri("https://dinext.example/"));

        var error = await Assert.ThrowsAsync<ExchangeException>(() => client.GetSnapshotAsync("P-1"));

        Assert.Equal("stale_revision", error.Code);
        Assert.Equal(409, error.StatusCode);
    }

    [Fact]
    public async Task ReceiptIsMissingOnlyForTheExplicitApiResponse()
    {
        var output = "{\"message\":{\"code\":\"receipt_missing\"}}";
        var batchId = Guid.NewGuid();
        using var http = new HttpClient(new Transport(_ => Reply(HttpStatusCode.NotFound, output)));
        var client = new ExchangeClient(http, new Uri("https://dinext.example/"));

        Assert.Null(await client.GetReceiptAsync("P-1", batchId));
        output = "<h1>Wrong server</h1>";
        var error = await Assert.ThrowsAsync<ExchangeException>(() => client.GetReceiptAsync("P-1", batchId));
        Assert.Equal(404, error.StatusCode);
    }

    [Theory]
    [InlineData("http://dinext.example/")]
    [InlineData("https://person:token@dinext.example/")]
    [InlineData("https://dinext.example/?secret=value")]
    public void ConnectionRequiresHttpsAndDoesNotAcceptSecretsInTheUrl(string uri)
    {
        using var http = new HttpClient();
        Assert.Throws<ArgumentException>(() => new ExchangeClient(http, new Uri(uri)));
    }

    private static HttpResponseMessage Reply(HttpStatusCode status, string json) => new(status)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed class Transport(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        public string? Body { get; private set; }
        public Uri? Uri { get; private set; }
        public HttpMethod? Method { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Method = request.Method;
            Uri = request.RequestUri;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(token);
            return send(request);
        }
    }
}
