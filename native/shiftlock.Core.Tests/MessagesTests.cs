using System.Globalization;

namespace Shiftlock.Core.Tests;

/// <summary>文面の読み込み・プレースホルダの置き換えと，時刻の整形．</summary>
public class MessagesTests
{
    [Theory]
    [InlineData("ja", "ja")]
    [InlineData("ja_kansai", "ja_kansai")]
    [InlineData("inm", "ja")]
    [InlineData(null, "ja")]
    [InlineData("xx", "ja")]
    public void ResolveLang(string? input, string expected)
    {
        Assert.Equal(expected, Messages.ResolveLang(input));
    }

    [Fact]
    public void Load_ReadsBothLanguages()
    {
        var ja = Messages.Load("ja");
        Assert.Equal("ja", ja.Lang);
        Assert.Equal("帰ってきた", ja["APP_BTN_KITAKU"]);
        Assert.StartsWith("[shiftlock] ", ja["RECORDS_KITAKU"]);

        var kansai = Messages.Load("ja_kansai");
        Assert.Equal("ja_kansai", kansai.Lang);
        Assert.Equal("帰ってきた", kansai["APP_BTN_KITAKU"]);
        Assert.NotEqual(ja["APP_NO_SHIFT"], kansai["APP_NO_SHIFT"]);

        // 知らない言語は標準語（配らない言語も，フォルダを渡さなければ標準語）
        Assert.Equal("ja", Messages.Load("inm").Lang);
        Assert.Equal("ja", Messages.Load(null).Lang);
    }

    // ---- 配らない言語（実行フォルダの messages.<lang>.json）．文面は合成．言語名は zz ----

    /// <summary>フォルダに messages.&lt;lang&gt;.json を置いて，そのフォルダを返す．</summary>
    private static string Put(TempFolder folder, string lang, string json, bool bom = false)
    {
        File.WriteAllText(folder.P($"messages.{lang}.json"), json, new System.Text.UTF8Encoding(bom));
        return folder.Dir;
    }

    [Fact]
    public void Load_Optional_OverridesKeysFromFile()
    {
        using var folder = new TempFolder();
        var dir = Put(folder, "zz", """{"APP_BTN_KITAKU":"ただいま","APP_PHASE":{"free":"ひま"}}""");
        var ja = Messages.Load("ja");

        var m = Messages.Load("zz", dir);

        Assert.Equal("zz", m.Lang);
        Assert.Equal("ただいま", m["APP_BTN_KITAKU"]);
        Assert.Equal("ひま", m.Map("APP_PHASE")["free"]);
        // 表は書かれたキーだけ替える（表ごと置き換えない）
        Assert.Equal(ja.Map("APP_PHASE")["hard"], m.Map("APP_PHASE")["hard"]);
        Assert.Equal(ja.Map("APP_PHASE").Keys.Order(), m.Map("APP_PHASE").Keys.Order());
        // 書いていないキーは標準語
        Assert.Equal(ja["APP_NO_SHIFT"], m["APP_NO_SHIFT"]);
    }

    [Fact]
    public void Load_Optional_NoFile_IsJa()
    {
        using var folder = new TempFolder();
        Assert.Equal("ja", Messages.Load("zz", folder.Dir).Lang);
        Assert.Equal("ja", Messages.Load("zz", folder.P("no-such-folder")).Lang);
        // フォルダを渡さない呼び方は外のファイルを探さない
        Assert.Equal("ja", Messages.Load("zz").Lang);
        Assert.Equal("ja", Messages.Load("zz", "").Lang);
    }

    [Theory]
    [InlineData("""{"APP_BTN_KITAKU":"た""")]                       // 書き出しの途中で切れた
    [InlineData("""{"APP_BTN_KITAKU":"ただいま"} x""")]             // 後ろにごみ
    [InlineData("""[{"APP_BTN_KITAKU":"ただいま"}]""")]             // いちばん外が表でない
    [InlineData("")]
    public void Load_Optional_BrokenFile_IsJa(string content)
    {
        using var folder = new TempFolder();
        var m = Messages.Load("zz", Put(folder, "zz", content));
        Assert.Equal("ja", m.Lang);
        Assert.Equal(Messages.Load("ja")["APP_BTN_KITAKU"], m["APP_BTN_KITAKU"]);
    }

    [Fact]
    public void Load_Optional_TooLargeFile_IsJa()
    {
        using var folder = new TempFolder();
        // JSON としては正しいが 1 MB を超える（知らないキーで水増し）
        var big = """{"APP_BTN_KITAKU":"ただいま","PAD":" """.TrimEnd() + new string('a', 1024 * 1024) + "\"}";
        var m = Messages.Load("zz", Put(folder, "zz", big));
        Assert.Equal("ja", m.Lang);
        Assert.Equal(Messages.Load("ja")["APP_BTN_KITAKU"], m["APP_BTN_KITAKU"]);
    }

    [Fact]
    public void Load_Optional_BadKeysFallBackOneByOne()
    {
        using var folder = new TempFolder();
        var dir = Put(folder, "zz", """
            {
              "APP_NEXT_SHIFT": "次 {dya}",
              "APP_BTN_KITAKU": {"a": "b"},
              "APP_PHASE": "x",
              "NO_SUCH": "y",
              "APP_NO_SHIFT": "{",
              "APP_BTN_NERU": 5,
              "APP_BTN_SHUPPATSU": null,
              "APP_BTN_OKITA": "おは"
            }
            """);
        var ja = Messages.Load("ja");

        var m = Messages.Load("zz", dir);

        Assert.Equal("zz", m.Lang);
        Assert.Equal("おは", m["APP_BTN_OKITA"]);
        Assert.Equal(ja["APP_NEXT_SHIFT"], m["APP_NEXT_SHIFT"]);       // 標準語に無い名前 {dya}
        Assert.Equal(ja["APP_BTN_KITAKU"], m["APP_BTN_KITAKU"]);       // 文のキーに表
        Assert.Equal(ja.Map("APP_PHASE")["free"], m.Map("APP_PHASE")["free"]);   // 表のキーに文
        Assert.Equal(ja["APP_NO_SHIFT"], m["APP_NO_SHIFT"]);           // 波かっこが閉じていない
        Assert.Equal(ja["APP_BTN_NERU"], m["APP_BTN_NERU"]);           // 数
        Assert.Equal(ja["APP_BTN_SHUPPATSU"], m["APP_BTN_SHUPPATSU"]); // null
        // ネイティブ版が使わないキーは足さない
        Assert.Throws<KeyNotFoundException>(() => m["NO_SUCH"]);
        Assert.Throws<KeyNotFoundException>(() => m.Map("APP_BTN_KITAKU"));
        Assert.Throws<KeyNotFoundException>(() => m["APP_PHASE"]);
    }

    [Fact]
    public void Load_Optional_BadMapEntriesFallBackOneByOne()
    {
        using var folder = new TempFolder();
        var dir = Put(folder, "zz", """{"APP_PHASE":{"free":"ひま","nai":"x","hard":3,"soft":"{a}"}}""");
        var ja = Messages.Load("ja");

        var phase = Messages.Load("zz", dir).Map("APP_PHASE");

        Assert.Equal("ひま", phase["free"]);
        Assert.Equal(ja.Map("APP_PHASE")["hard"], phase["hard"]);   // 数
        Assert.Equal(ja.Map("APP_PHASE")["soft"], phase["soft"]);   // 標準語に無い名前
        Assert.False(phase.ContainsKey("nai"));                     // 標準語の表に無い中のキー
    }

    [Fact]
    public void Load_Optional_UnreadableStringFallsBackAlone()
    {
        using var folder = new TempFolder();
        // 片方だけのサロゲート（JSON としては通るが文字列にできない）．そのキーだけ標準語
        var dir = Put(folder, "zz", """{"APP_BTN_KITAKU":"\ud800","APP_BTN_OKITA":"おは"}""");

        var m = Messages.Load("zz", dir);

        Assert.Equal("zz", m.Lang);
        Assert.Equal(Messages.Load("ja")["APP_BTN_KITAKU"], m["APP_BTN_KITAKU"]);
        Assert.Equal("おは", m["APP_BTN_OKITA"]);
    }

    [Fact]
    public void Load_Optional_PlaceholderSubsetIsAllowed()
    {
        using var folder = new TempFolder();
        var dir = Put(folder, "zz", """{"APP_NEXT_SHIFT":"次はまだ","CONFIG_NOT_DICT":"{key} は {{}}"}""");

        var m = Messages.Load("zz", dir);

        // 引数を減らした文と，{{ }}（波かっこそのもの）は通す
        Assert.Equal("次はまだ", m.Format("APP_NEXT_SHIFT", ("day", "x")));
        Assert.Equal("usage は {}", m.Format("CONFIG_NOT_DICT", ("key", "usage")));
    }

    [Theory]
    [InlineData("Zz")]
    [InlineData("z-z")]
    [InlineData("zz.x")]
    [InlineData("1zz")]
    [InlineData("_zz")]
    [InlineData("")]
    [InlineData("a23456789012345678901234567890123")]   // 33 文字
    public void Load_Optional_BadName_DoesNotLookForFile(string lang)
    {
        using var folder = new TempFolder();
        // 名前の決まりを見なければ読めてしまう場所に置いておく
        var dir = Put(folder, lang, """{"APP_BTN_KITAKU":"ただいま"}""");

        var m = Messages.Load(lang, dir);

        Assert.Equal("ja", m.Lang);
        Assert.Equal(Messages.Load("ja")["APP_BTN_KITAKU"], m["APP_BTN_KITAKU"]);
    }

    [Theory]
    [InlineData("x/../../zz")]
    [InlineData(@"x\..\..\zz")]
    [InlineData("sub/zz")]
    public void Load_Optional_NameWithPath_DoesNotLeaveFolder(string lang)
    {
        using var folder = new TempFolder();
        // 名前の決まりを見なければ読めてしまう場所に置く:
        // <inner>/messages.x/../../zz.json は 1 つ上の zz.json，<inner>/messages.sub/zz.json は下のフォルダ
        var inner = folder.P("inner");
        Directory.CreateDirectory(Path.Combine(inner, "messages.sub"));
        File.WriteAllText(Path.Combine(inner, "messages.sub", "zz.json"), """{"APP_BTN_KITAKU":"ただいま"}""");
        File.WriteAllText(folder.P("zz.json"), """{"APP_BTN_KITAKU":"ただいま"}""");

        var m = Messages.Load(lang, inner);

        Assert.Equal("ja", m.Lang);
        Assert.Equal(Messages.Load("ja")["APP_BTN_KITAKU"], m["APP_BTN_KITAKU"]);
    }

    [Fact]
    public void Load_Optional_NameOf32CharsIsRead()
    {
        using var folder = new TempFolder();
        const string lang = "a2345678901234567890123456789_12";
        Assert.Equal(32, lang.Length);
        Assert.Equal(lang, Messages.Load(lang, Put(folder, lang, """{"APP_BTN_KITAKU":"ただいま"}""")).Lang);
    }

    [Theory]
    [InlineData("ja")]
    [InlineData("ja_kansai")]
    public void Load_BuiltIn_IgnoresExternalFile(string lang)
    {
        using var folder = new TempFolder();
        var dir = Put(folder, lang, """{"APP_BTN_KITAKU":"x"}""");

        var m = Messages.Load(lang, dir);

        Assert.Equal(lang, m.Lang);
        Assert.Equal(Messages.Load(lang)["APP_BTN_KITAKU"], m["APP_BTN_KITAKU"]);
    }

    [Fact]
    public void Load_Optional_AcceptsBom()
    {
        using var folder = new TempFolder();
        var m = Messages.Load("zz", Put(folder, "zz", """{"APP_BTN_KITAKU":"ただいま"}""", bom: true));
        Assert.Equal("zz", m.Lang);
        Assert.Equal("ただいま", m["APP_BTN_KITAKU"]);
    }

    [Fact]
    public void Map_ReturnsNestedTable()
    {
        var m = Messages.Load("ja");
        var phase = m.Map("APP_PHASE");
        Assert.Equal(new[] { "free", "go", "go_last", "hard", "lastcall", "soft" }, phase.Keys.Order());
        Assert.Equal("いまは自由時間", phase["free"]);
    }

    [Fact]
    public void MissingKey_Throws()
    {
        var m = Messages.Load("ja");
        Assert.Throws<KeyNotFoundException>(() => m["NO_SUCH_KEY"]);
        Assert.Throws<KeyNotFoundException>(() => m.Map("NO_SUCH_KEY"));
        // 型の違うキー（表を文として，文を表として引く）も同じ扱い
        Assert.Throws<KeyNotFoundException>(() => m["APP_PHASE"]);
        Assert.Throws<KeyNotFoundException>(() => m.Map("APP_BTN_KITAKU"));
    }

    [Fact]
    public void Format_FillsNamedPlaceholders()
    {
        Assert.Equal("1とx", Messages.Fill("{a}と{b}", ("a", 1), ("b", "x")));
        Assert.Equal("次の乗務  12/01(火)", Messages.Load("ja").Format("APP_NEXT_SHIFT", ("day", "12/01(火)")));
        // 同じ名前が 2 回出てもよい．使わない引数は無視する（Python の str.format と同じ）
        Assert.Equal("x-x", Messages.Fill("{a}-{a}", ("a", "x"), ("b", "y")));
        Assert.Equal("", Messages.Fill(""));
    }

    [Fact]
    public void Fill_UnescapesDoubledBraces()
    {
        Assert.Equal("usage は {...}", Messages.Fill("{key} は {{...}}", ("key", "usage")));
        Assert.Equal("usage は {...} の形で書いてね（settings.cmd で直せる）",
            Messages.Load("ja").Format("CONFIG_NOT_DICT", ("key", "usage")));
    }

    [Fact]
    public void Fill_ValueWithBracesIsNotReinterpreted()
    {
        // 埋めた値の中の波かっこは置き換えの対象にしない
        Assert.Equal("{b}", Messages.Fill("{a}", ("a", "{b}"), ("b", "x")));
    }

    [Fact]
    public void Fill_MissingArgumentThrows()
    {
        Assert.Throws<ArgumentException>(() => Messages.Fill("{a}と{b}", ("a", 1)));
    }

    [Theory]
    [InlineData("{a")]
    [InlineData("a}")]
    [InlineData("{}")]
    public void Fill_BrokenTemplateThrows(string template)
    {
        Assert.Throws<FormatException>(() => Messages.Fill(template, ("a", 1)));
    }

    [Fact]
    public void Fill_NumbersDoNotFollowCurrentCulture()
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("fi-FI");   // 小数点が「,」の文化
            Assert.Equal("2.5", Messages.Fill("{h}", ("h", 2.5)));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public void FmtDur()
    {
        var m = Messages.Load("ja");
        Assert.Equal("30分", TimeUtil.FmtDur(TimeSpan.FromMinutes(30), m));
        Assert.Equal("2時間30分", TimeUtil.FmtDur(TimeSpan.FromMinutes(150), m));
        Assert.Equal("59分", TimeUtil.FmtDur(new TimeSpan(0, 59, 59), m));
        Assert.Equal("1時間0分", TimeUtil.FmtDur(TimeSpan.FromMinutes(60), m));
        Assert.Equal("0分", TimeUtil.FmtDur(TimeSpan.Zero, m));
        // 24 時間を超えても時間で数える（日に繰り上げない）
        Assert.Equal("25時間5分", TimeUtil.FmtDur(new TimeSpan(1, 1, 5, 0), m));
    }

    [Fact]
    public void Fmt_IsZeroPadded()
    {
        var t = new DateTime(2026, 12, 1, 7, 5, 0);
        Assert.Equal("07:05", TimeUtil.Fmt(t));
        Assert.Equal("12/01 07:05", TimeUtil.FmtD(t));
        Assert.Equal("2026-12-01T07:05", TimeUtil.Iso(t));
        Assert.Equal("2026-12-01T07:05", TimeUtil.Iso(t.AddSeconds(59)));
    }

    [Fact]
    public void Fmt_DoesNotFollowCurrentCulture()
    {
        // 区切りや暦が文化の設定で変わらない（和暦や「.」区切りの環境でも同じ文字列）
        var before = CultureInfo.CurrentCulture;
        try
        {
            var t = new DateTime(2026, 12, 1, 7, 5, 0);
            var jp = new CultureInfo("ja-JP");
            jp.DateTimeFormat.Calendar = new JapaneseCalendar();
            CultureInfo.CurrentCulture = jp;
            Assert.Equal("2026-12-01T07:05", TimeUtil.Iso(t));
            Assert.Equal("12/01 07:05", TimeUtil.FmtD(t));
            CultureInfo.CurrentCulture = new CultureInfo("fi-FI");
            Assert.Equal("07:05", TimeUtil.Fmt(t));
            Assert.Equal("12/01 07:05", TimeUtil.FmtD(t));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Theory]
    [InlineData("8:00", 8, 0)]
    [InlineData("08:00", 8, 0)]
    [InlineData("17:30", 17, 30)]
    [InlineData(" 7 : 05 ", 7, 5)]
    public void At_AcceptsLooseTime(string hm, int h, int min)
    {
        Assert.Equal(new DateTime(2026, 12, 1, h, min, 0), TimeUtil.At(new DateOnly(2026, 12, 1), hm));
    }

    [Theory]
    [InlineData("")]
    [InlineData("8")]
    [InlineData("8:00:00")]
    [InlineData("24:00")]
    [InlineData("8:60")]
    [InlineData("a:b")]
    public void At_BadTimeThrows(string hm)
    {
        Assert.Throws<FormatException>(() => TimeUtil.At(new DateOnly(2026, 12, 1), hm));
    }

    [Fact]
    public void WdJa_StartsOnMonday()
    {
        Assert.Equal(7, TimeUtil.WdJa.Length);
        Assert.Equal('月', TimeUtil.WdJa[0]);
        Assert.Equal('日', TimeUtil.WdJa[6]);
    }
}
