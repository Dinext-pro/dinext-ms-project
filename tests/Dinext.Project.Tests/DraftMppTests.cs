using System.Text;
using Dinext.Project.DesktopProbe;
using Xunit;

namespace Dinext.Project.Tests;

public sealed class DraftMppTests
{
    private const string Revision = "98f3668e-8c43-4feb-a9dc-8b8c8a118603";
    private const string TaskId = "7ca1e055-c04c-4631-9d61-b130ce3ab32c";

    [Theory]
    [InlineData("\"start\":\"2027-03-05\"")]
    [InlineData("\"name\":\"Повтор\"")]
    public void UnknownOrDuplicateTaskFieldsAreRejected(string extra)
    {
        var input = Manifest($$"""{"taskId":"{{TaskId}}","name":"Эскиз",{{extra}}}""");
        Assert.Throws<InvalidDataException>(() => DraftMpp.Parse(input));
    }

    [Fact]
    public void OnlyUniqueStableTaskIdsAndDraftKindAreAccepted()
    {
        var row = $$"""{"taskId":"{{TaskId}}","name":"Эскиз"}""";
        Assert.Throws<InvalidDataException>(() => DraftMpp.Parse(Manifest($"{row},{row}")));
        Assert.Throws<InvalidDataException>(() => DraftMpp.Parse(Manifest(row, "approved")));
        Assert.Throws<InvalidDataException>(() => DraftMpp.Parse(Manifest(row.Replace(TaskId, "task"))));
    }

    [Fact]
    public void ReadbackRetainsExactTitleAndTaskUidWithoutImplyingSchedule()
    {
        var manifest = DraftMpp.Parse(Manifest($$"""{"taskId":"{{TaskId}}","name":"Эскиз"}"""));
        var artifact = Readback();
        var binding = Assert.Single(DraftMpp.CheckReadback(manifest, artifact));

        Assert.Equal(Guid.Parse(TaskId), binding.TaskId);
        Assert.Equal(14, binding.UniqueId);
        Assert.Throws<InvalidDataException>(() => DraftMpp.CheckReadback(manifest, artifact with { DocumentTitle = "План" }));
        Assert.Throws<InvalidDataException>(() => DraftMpp.CheckReadback(manifest, artifact with
        {
            Fields = [artifact.Fields[0] with { StartText = "5 марта" }],
        }));
    }

    [Fact]
    public void HiddenDatesLinksOrCalendarsBlockTheDraft()
    {
        var manifest = DraftMpp.Parse(Manifest($$"""{"taskId":"{{TaskId}}","name":"Эскиз"}"""));
        var artifact = Readback();
        var row = artifact.Model.Tasks[0];
        var scheduled = row with { Schedule = row.Schedule with { Start = new DateTime(2027, 3, 5) } };
        Assert.Throws<InvalidDataException>(() => DraftMpp.CheckReadback(manifest, artifact with
        {
            Model = artifact.Model with { Tasks = [scheduled] },
        }));
        Assert.Throws<InvalidDataException>(() => DraftMpp.CheckReadback(manifest, artifact with
        {
            Model = artifact.Model with { Tasks = [row with { Calendar = "Особый" }] },
        }));
        Assert.Throws<InvalidDataException>(() => DraftMpp.CheckReadback(manifest, artifact with
        {
            Model = artifact.Model with { Dependencies = [new(14, 15, 1, 0, 3)] },
        }));
    }

    [Fact]
    public void DraftScheduleRejectionIdentifiesNonemptyFieldsWithoutQuotingDatesOrCustomText()
    {
        var manifest = DraftMpp.Parse(Manifest($$"""{"taskId":"{{TaskId}}","name":"Эскиз"}"""));
        var artifact = Readback();
        var row = artifact.Model.Tasks[0];
        var scheduled = row with { Schedule = row.Schedule with { Start = new DateTime(2027, 3, 5), DurationMinutes = 480 } };
        var fields = artifact.Fields[0] with { StartText = "Текст поля", FinishText = "НД", DurationText = "?" };
        var error = Assert.Throws<InvalidDataException>(() => DraftMpp.CheckReadback(manifest, artifact with
        {
            Model = artifact.Model with { Tasks = [scheduled] },
            Fields = [fields],
        }));

        Assert.Contains("Start=set, Finish=unset, DurationMinutes=480", error.Message);
        Assert.Contains("StartText=nonempty (10 characters), FinishText='НД', DurationText='?'", error.Message);
        Assert.DoesNotContain("Текст поля", error.Message);
        Assert.DoesNotContain("2027", error.Message);
    }

    private static byte[] Manifest(string rows, string kind = "draft") =>
        Encoding.UTF8.GetBytes($$"""{"schemaVersion":1,"kind":"{{kind}}","revisionId":"{{Revision}}","tasks":[{{rows}}]}""");

    private static DraftReadback Readback()
    {
        var row = new DesktopTask(14, "Эскиз", "1", 1, true, false, false, 0, false, null,
            new(null, null, null, null, null, null), new(null, null, 0), new(0, 0, 0, 0), new(0, null, null));
        return new("Черновик", "Standard", new(null, [row], [], [], [], [], []), [new(14, null, null, null)]);
    }
}
