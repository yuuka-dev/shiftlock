using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Shiftlock.Core;

/// <summary>
/// ユーザー向けの文面．Python の言語ファイル（pc/shiftlock/i18n/）から書き出した JSON
/// （native/shared/messages.&lt;lang&gt;.json．pc/tools/export_native.py が作る）を埋め込みリソースから読む．
/// 文は C# に直書きしない．
/// 配らない言語（inm など）は，実行フォルダに置いた同じ形の messages.&lt;lang&gt;.json で標準語を上書きする
/// （docs/superpowers/specs/2026-11-26-native-optional-lang-design.md）．
/// </summary>
public sealed class Messages
{
    /// <summary>lang が無い・知らない値のとき，配らない言語のファイルが無い・読めないときの言語．上書きの土台でもある．</summary>
    private const string FallbackLang = "ja";

    /// <summary>埋め込んで配る言語．</summary>
    private static readonly string[] Langs = ["ja", "ja_kansai"];

    /// <summary>配らない言語の名前の長さの上限．</summary>
    private const int MaxLangLength = 32;

    /// <summary>配らない言語のファイルの大きさの上限（1 MB）．これより大きければ読まない．</summary>
    private const long MaxExternalBytes = 1024 * 1024;

    private readonly Dictionary<string, string> _texts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyDictionary<string, string>> _maps = new(StringComparer.Ordinal);

    private Messages(string lang)
    {
        Lang = lang;
    }

    /// <summary>読み込んだ言語（"ja"・"ja_kansai"，または実行フォルダのファイルを読めた配らない言語の名前）．</summary>
    public string Lang { get; }

    /// <summary>設定の lang を，埋め込みで持っている言語の名前にする．それ以外・null は "ja"．</summary>
    public static string ResolveLang(string? lang) =>
        lang is not null && Array.IndexOf(Langs, lang) >= 0 ? lang : FallbackLang;

    /// <summary>
    /// 文面を読む．"ja"・"ja_kansai" は埋め込みの JSON（dir は見ない）．
    /// それ以外の名前は，dir（shifts.json のあるフォルダ）に messages.&lt;lang&gt;.json が在れば，
    /// 標準語を土台にそのファイルのキーで上書きする．在らない・読めない・dir を渡さないときは "ja"．
    /// 外のファイルが原因の例外は出さない（hook・見張り・画面を落とさない）．
    /// </summary>
    public static Messages Load(string? lang, string? dir = null)
    {
        if (lang is null || Array.IndexOf(Langs, lang) >= 0 || string.IsNullOrEmpty(dir) || !IsOptionalName(lang))
        {
            return LoadEmbedded(ResolveLang(lang));
        }
        return LoadOptional(lang, dir) ?? LoadEmbedded(FallbackLang);
    }

    /// <summary>埋め込みの JSON を読む．label は Lang に入れる名前（無ければ name）．</summary>
    private static Messages LoadEmbedded(string name, string? label = null)
    {
        var resource = $"messages.{name}.json";
        using var stream = typeof(Messages).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"埋め込みリソース {resource} が無い");
        using var doc = JsonDocument.Parse(stream);
        var m = new Messages(label ?? name);
        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.String)
            {
                m._texts[prop.Name] = prop.Value.GetString()!;
            }
            else if (prop.Value.ValueKind == JsonValueKind.Object)
            {
                var map = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var sub in prop.Value.EnumerateObject())
                {
                    map[sub.Name] = sub.Value.GetString()
                        ?? throw new InvalidOperationException($"{resource}: {prop.Name}.{sub.Name} が文字列ではない");
                }
                m._maps[prop.Name] = map;
            }
            else
            {
                throw new InvalidOperationException($"{resource}: {prop.Name} が文字列でも表でもない");
            }
        }
        return m;
    }

    /// <summary>
    /// 配らない言語の名前の決まり（^[a-z][a-z0-9_]*$，32 文字まで）．ファイル名に入れるので，
    /// 区切りや ".." を含む名前でフォルダの外を読まないようにする．起動を遅くしないため正規表現は使わない．
    /// </summary>
    private static bool IsOptionalName(string lang)
    {
        if (lang.Length is 0 or > MaxLangLength || lang[0] is < 'a' or > 'z')
        {
            return false;
        }
        foreach (var c in lang)
        {
            if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '_'))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// dir の messages.&lt;lang&gt;.json で標準語を上書きした文面．ファイルが無い・大きすぎる・JSON として読めない・
    /// いちばん外が表でないときは null（呼ぶ側が標準語にする）．途中まで上書きしたものは返さない．
    /// </summary>
    private static Messages? LoadOptional(string lang, string dir)
    {
        try
        {
            var path = Path.Combine(dir, $"messages.{lang}.json");
            if (!File.Exists(path))
            {
                return null;
            }
            // 書き出しの置き換え（export_native.py --optional）を邪魔しないよう，共有を広く取って開く
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > MaxExternalBytes)
            {
                return null;
            }
            // ストリームから読む（先頭の BOM は読み飛ばされる）
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            var m = LoadEmbedded(FallbackLang, lang);
            m.Overlay(doc.RootElement);
            return m;
        }
        catch (Exception)
        {
            // 外のファイルのせいで落とさない（読めない・壊れている・書き出しの途中）．標準語で出す
            return null;
        }
    }

    /// <summary>
    /// 外のファイルのキーのうち，標準語に同じキーが同じ形（文なら文，表なら表）で在るものだけ上書きする．
    /// 表は中のキーごとに見る（書かれた中のキーだけ替える）．合わないキーは標準語のまま．
    /// </summary>
    private void Overlay(JsonElement root)
    {
        foreach (var prop in root.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.String)
            {
                if (_texts.TryGetValue(prop.Name, out var standard) && TryOverride(prop.Value, standard, out var text))
                {
                    _texts[prop.Name] = text;
                }
            }
            else if (prop.Value.ValueKind == JsonValueKind.Object && _maps.TryGetValue(prop.Name, out var standardMap))
            {
                Dictionary<string, string>? map = null;
                foreach (var sub in prop.Value.EnumerateObject())
                {
                    if (standardMap.TryGetValue(sub.Name, out var standard) && TryOverride(sub.Value, standard, out var text))
                    {
                        map ??= new Dictionary<string, string>(standardMap, StringComparer.Ordinal);
                        map[sub.Name] = text;
                    }
                }
                if (map is not null)
                {
                    _maps[prop.Name] = map;
                }
            }
        }
    }

    /// <summary>
    /// 上書きしてよい文なら text に入れて true．条件: 文字列で，波かっこが Fill の規則で読めて，
    /// {name} の名前が標準語の同じ文に在る名前だけ（知らない名前は，使う場面で ArgumentException になるため）．
    /// </summary>
    private static bool TryOverride(JsonElement value, string standard, out string text)
    {
        text = "";
        if (value.ValueKind != JsonValueKind.String)
        {
            return false;
        }
        try
        {
            var candidate = value.GetString()!;
            if (candidate.AsSpan().IndexOfAny('{', '}') >= 0)
            {
                var allowed = new List<string>();
                Expand(standard, name =>
                {
                    allowed.Add(name);
                    return "";
                });
                Expand(candidate, name => allowed.Contains(name) ? "" : throw new ArgumentException(name));
            }
            text = candidate;
            return true;
        }
        catch (Exception e) when (e is FormatException or ArgumentException or InvalidOperationException)
        {
            // 波かっこが壊れている／知らない名前／文字列として読めない（片方だけのサロゲート）
            return false;
        }
    }

    /// <summary>文だけの Messages を作る（テストで文のキーを合成するため．配る文面は Load が読む）．</summary>
    public static Messages FromTexts(string lang, IReadOnlyDictionary<string, string> texts)
    {
        var m = new Messages(ResolveLang(lang));
        foreach (var (key, text) in texts)
        {
            m._texts[key] = text;
        }
        return m;
    }

    /// <summary>文を引く．無いキー（表のキーを含む）は KeyNotFoundException．</summary>
    public string this[string key] =>
        _texts.TryGetValue(key, out var text) ? text : throw new KeyNotFoundException($"文面 {key} が無い");

    /// <summary>表（Python 側で辞書の文面）を引く．無いキー（文のキーを含む）は KeyNotFoundException．</summary>
    public IReadOnlyDictionary<string, string> Map(string key) =>
        _maps.TryGetValue(key, out var map) ? map : throw new KeyNotFoundException($"文面の表 {key} が無い");

    /// <summary>文を引いて {name} を埋める．</summary>
    public string Format(string key, params (string Name, object? Value)[] args) => Fill(this[key], args);

    /// <summary>
    /// テンプレートの {name} を args の値で埋める（Python の str.format のうち，名前付きの置き換えだけ）．
    /// {{ と }} は波かっこそのもの．テンプレートに在って args に無い名前は ArgumentException，
    /// 閉じていない波かっこや空の {} は FormatException．使わない引数は無視する．
    /// 数は文化に依らない表記で入れる．Python と表記が変わる値（5.0 など）は呼ぶ側で文字列にして渡す．
    /// </summary>
    public static string Fill(string template, params (string Name, object? Value)[] args) =>
        Expand(template, name => Text(Lookup(name, args, template)));

    /// <summary>
    /// テンプレートを読み，{name} を value(name) の結果に置き換える．波かっこの規則はここだけに書く
    /// （Fill と，配らない言語の文の確かめが同じ規則を使う）．
    /// </summary>
    private static string Expand(string template, Func<string, string> value)
    {
        var sb = new StringBuilder(template.Length + 16);
        var i = 0;
        while (i < template.Length)
        {
            var c = template[i];
            if (c == '{')
            {
                if (i + 1 < template.Length && template[i + 1] == '{')
                {
                    sb.Append('{');
                    i += 2;
                    continue;
                }
                var end = template.IndexOf('}', i + 1);
                if (end < 0)
                {
                    throw new FormatException($"波かっこが閉じていない: {template}");
                }
                var name = template[(i + 1)..end];
                if (name.Length == 0 || name.Contains('{'))
                {
                    throw new FormatException($"プレースホルダの名前が変: {template}");
                }
                sb.Append(value(name));
                i = end + 1;
            }
            else if (c == '}')
            {
                if (i + 1 < template.Length && template[i + 1] == '}')
                {
                    sb.Append('}');
                    i += 2;
                    continue;
                }
                throw new FormatException($"波かっこが開いていない: {template}");
            }
            else
            {
                sb.Append(c);
                i++;
            }
        }
        return sb.ToString();
    }

    private static object? Lookup(string name, (string Name, object? Value)[] args, string template)
    {
        foreach (var (argName, value) in args)
        {
            if (argName == name)
            {
                return value;
            }
        }
        throw new ArgumentException($"{{{name}}} に入れる値が無い: {template}", nameof(args));
    }

    private static string Text(object? value) => value switch
    {
        null => "",
        string s => s,
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };
}
