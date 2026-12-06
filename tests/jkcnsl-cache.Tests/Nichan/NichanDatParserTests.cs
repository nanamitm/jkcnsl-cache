using jkcnsl_cache.Nichan;

namespace jkcnsl_cache.Tests.Nichan;

public class NichanDatParserTests
{
    [Fact]
    public void BodyToComment_JoinsLinesAndStripsTags()
    {
        Assert.Equal("1行目 2行目 リンク",
            NichanDatParser.BodyToComment(" 1行目 <br> 2行目 <br> <a href=\"x\">リンク</a> ", 4, 120));
    }

    [Fact]
    public void BodyToComment_SkipsAsciiArtWithTooManyLines()
    {
        Assert.Null(NichanDatParser.BodyToComment("a<br>b<br>c<br>d<br>e", 4, 120));
    }

    [Fact]
    public void BodyToComment_DecodesNumericReferencesWithoutSemicolon()
    {
        // NG ワードよけの "&#97b"（; なし）をブラウザと同じく "ab" と読む
        Assert.Equal("abc", NichanDatParser.BodyToComment("&#97bc", 4, 120));
    }

    [Fact]
    public void BodyToComment_RemovesInvisibleFormatCharactersButKeepsEmojiJoiners()
    {
        // ゼロ幅スペース (U+200B) と右から左への上書き (U+202E) で NG ワードを分断したもの
        Assert.Equal("NGワード", NichanDatParser.BodyToComment("NG​ワ‮ード", 4, 120));
        // ZWJ (U+200D) でつないだ家族の絵文字はそのまま残す
        var family = "👨‍👩‍👧";
        Assert.Equal(family, NichanDatParser.BodyToComment(family, 4, 120));
    }

    [Fact]
    public void BodyToComment_DoesNotSplitSurrogatePairWhenTruncating()
    {
        // 切り詰め位置（119 文字目）に絵文字（サロゲートペア）がかかる
        var body = new string('あ', 118) + "&#128512;" + "いいい";

        var text = NichanDatParser.BodyToComment(body, 4, 120)!;

        Assert.True(text.Length <= 120);
        Assert.EndsWith("…", text);
        Assert.DoesNotContain(text, c => char.IsSurrogate(c));
    }

    [Fact]
    public void BodyToComment_KeepsWholeEmojiWhenItFits()
    {
        var body = new string('あ', 117) + "&#128512;" + "いいい";

        var text = NichanDatParser.BodyToComment(body, 4, 120)!;

        Assert.EndsWith("😀…", text);
        Assert.Equal(120, text.Length);
    }

    [Fact]
    public void ParseDateField_ReadsJstTimeAndId()
    {
        var (postedAt, id) = NichanDatParser.ParseDateField("2026/12/06(日) 21:05:09.47 ID:AbC/dEf0");

        Assert.Equal(new DateTimeOffset(2026, 12, 6, 21, 5, 9, 470, TimeSpan.FromHours(9)), postedAt);
        Assert.Equal("AbC/dEf0", id);
    }

    [Fact]
    public void ParseSubjectLine_ReadsKeyTitleAndCount()
    {
        var entry = NichanDatParser.ParseSubjectLine("1764990000.dat<>テレ東実況 &amp; Part1 (92)");

        Assert.Equal(new NichanSubjectEntry("1764990000", "テレ東実況 & Part1", 92), entry);
    }

    [Theory]
    [InlineData("1764990000.dat<>count overflow (99999999999)")]
    [InlineData("not a subject line")]
    public void ParseSubjectLine_ReturnsNullForUnusableLines(string line)
    {
        Assert.Null(NichanDatParser.ParseSubjectLine(line));
    }
}
