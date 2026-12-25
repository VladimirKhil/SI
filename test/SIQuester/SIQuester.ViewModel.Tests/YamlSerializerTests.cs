using SIPackages;
using System.Reflection;

namespace SIQuester.ViewModel.Tests;

[TestFixture]
internal sealed class YamlSerializerTests
{
    [Test]
    public void PackageRoundTrip_PreservesNestedData()
    {
        var package = new Package { Name = "Package", ID = "package-id" };
        package.Tags.Add("tag");
        package.Info.Authors.Add("author");
        package.Info.Sources.Add("source");
        package.Info.Comments.Text = "comment";
        var round = new Round { Name = "Round" };
        var theme = new Theme { Name = "Theme" };
        var question = new Question { Price = 100, Script = new Script() };
        question.Right.Add("right");
        question.Wrong.Add("wrong");
        question.Parameters.Add("question", new StepParameter { SimpleValue = "text" });
        var step = new Step();
        step.AddSimpleParameter("step", "value");
        question.Script.Steps.Add(step);
        theme.Questions.Add(question);
        round.Themes.Add(theme);
        package.Rounds.Add(round);

        var serializerType = typeof(QDocument).Assembly
            .GetType("SIQuester.ViewModel.Serializers.YamlSerializer", throwOnError: true)!;
        var serialize = serializerType.GetMethod("SerializePackage", BindingFlags.Static | BindingFlags.NonPublic)!;
        var deserialize = serializerType.GetMethod("DeserializePackage", BindingFlags.Static | BindingFlags.NonPublic)!;
        using var writer = new StringWriter();
        serialize.Invoke(null, new object[] { writer, package });
        using var reader = new StringReader(writer.ToString());
        var restored = (Package)deserialize.Invoke(null, new object[] { reader })!;

        Assert.That(restored.ID, Is.EqualTo("package-id"));
        Assert.That(restored.Tags, Is.EqualTo(new[] { "tag" }));
        Assert.That(restored.Info.Authors, Is.EqualTo(new[] { "author" }));
        Assert.That(restored.Info.Sources, Is.EqualTo(new[] { "source" }));
        Assert.That(restored.Info.Comments.Text, Is.EqualTo("comment"));
        var restoredQuestion = restored.Rounds.Single().Themes.Single().Questions.Single();
        Assert.That(restoredQuestion.Price, Is.EqualTo(100));
        Assert.That(restoredQuestion.Right, Is.EqualTo(new[] { "right" }));
        Assert.That(restoredQuestion.Wrong, Is.EqualTo(new[] { "wrong" }));
        Assert.That(restoredQuestion.Parameters["question"].SimpleValue, Is.EqualTo("text"));
        Assert.That(restoredQuestion.Script!.Steps.Single().TryGetSimpleParameter("step"), Is.EqualTo("value"));
    }
}
