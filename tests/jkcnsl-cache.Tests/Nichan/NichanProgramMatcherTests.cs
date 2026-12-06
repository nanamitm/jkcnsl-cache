using jkcnsl_cache.Nichan;

namespace jkcnsl_cache.Tests.Nichan;

// NichanProgramMatcher のコメントに書かれている例
public class NichanProgramMatcherTests
{
    [Fact]
    public void BuildKeys_DropsMarksEpisodeAndSubtitle()
    {
        var keys = NichanProgramMatcher.BuildKeys("[再]バジリスク 〜甲賀忍法帖〜 ＃６「降涙恋慕」");

        Assert.Contains("バジリスク甲賀忍法帖", keys);
        Assert.Contains("バジリスク", keys);
    }

    [Fact]
    public void BuildKeys_UsesQuotedTitleAfterGenre()
    {
        var keys = NichanProgramMatcher.BuildKeys("アニメ「ふしぎの海のナディア」４Ｋリマスター版（３２）");

        Assert.Contains("ふしぎの海のナディア", keys);
    }

    [Theory]
    [InlineData("ニュース")]
    [InlineData("[字]天気予報")]
    [InlineData("")]
    public void BuildKeys_IgnoresGenericTitles(string title)
    {
        Assert.Empty(NichanProgramMatcher.BuildKeys(title));
    }

    [Theory]
    [InlineData("メシドラディーン・フジオカが育った…", "メシドラ　 ゲスト：ディーン・フジオカ")]
    [InlineData("開運!なんでも鑑定団", "なんでも鑑定団 ★2")]
    [InlineData("[再]バジリスク 〜甲賀忍法帖〜 ＃６「降涙恋慕」", "バジリスク 甲賀忍法帖 実況スレ")]
    public void MatchesThread_MatchesTheProgramsThread(string program, string threadTitle)
    {
        Assert.True(NichanProgramMatcher.MatchesThread(threadTitle, NichanProgramMatcher.BuildKeys(program)));
    }

    [Fact]
    public void MatchesThread_DoesNotMatchAnotherProgram()
    {
        Assert.False(NichanProgramMatcher.MatchesThread("テレ東実況 Part123",
            NichanProgramMatcher.BuildKeys("開運!なんでも鑑定団")));
    }
}
