using Kodama.Core;

namespace Kodama.Tests;

/// <summary>アドレス帳（AddressBook）。足す・書き換える・消す・探す・番号から名前を引く・CSV に残す。</summary>
public class AddressBookTests
{
    [Fact]
    public void 足すと名前の順に並ぶ()
    {
        var book = new AddressBook();
        // 並びは Windows の日本語の並び（かなは五十音順。英字はかなより前）。
        book.Add("ないせん", "202");
        book.Add("きょてん", "00600002222");
        book.Add("Alice", "sip:alice@example.com");
        book.Add("あおやま", "203");
        Assert.Equal(new[] { "Alice", "あおやま", "きょてん", "ないせん" }, book.Entries.Select(e => e.Name));
    }

    [Theory]
    [InlineData("", "201", "名前が空")]
    [InlineData("  ", "201", "名前が空")]
    [InlineData("内線", "", "番号が空")]
    [InlineData("内線", "20\t1", "使えない文字")]
    [InlineData("内線", "201\n", null)]
    public void 名前か番号がおかしければ足さない(string name, string number, string? message)
    {
        var book = new AddressBook();
        if (message is null)
        {
            // 前後の空白と改行は取るので、足せる。
            Assert.Equal("201", book.Add(name, number).Number);
            return;
        }
        var ex = Assert.Throws<ArgumentException>(() => book.Add(name, number));
        Assert.Contains(message, ex.Message);
        Assert.Empty(book.Entries);
    }

    [Fact]
    public void 長すぎる名前と番号は足さない()
    {
        var book = new AddressBook();
        Assert.Throws<ArgumentException>(() => book.Add(new string('あ', AddressBook.MaxNameLength + 1), "201"));
        Assert.Throws<ArgumentException>(() => book.Add("長い", new string('1', AddressBook.MaxNumberLength + 1)));
        book.Add(new string('あ', AddressBook.MaxNameLength), new string('1', AddressBook.MaxNumberLength));
        Assert.Single(book.Entries);
    }

    [Fact]
    public void 書き換えると並び直り_消すといなくなる()
    {
        var book = new AddressBook();
        var a = book.Add("あ", "201");
        book.Add("い", "202");
        var z = book.Update(a, "ん", "203", "メモ");
        Assert.Equal(new[] { "い", "ん" }, book.Entries.Select(e => e.Name));
        Assert.Equal(new AddressEntry("ん", "203", "メモ"), z);
        Assert.Throws<InvalidOperationException>(() => book.Update(a, "x", "1"));
        Assert.True(book.Remove(z));
        Assert.False(book.Remove(z));
        Assert.Equal(new[] { "い" }, book.Entries.Select(e => e.Name));
    }

    [Fact]
    public void 発信に使う文字列は_見やすさの記号を取って半角にする()
    {
        Assert.Equal("00600002222", new AddressEntry("x", "0-06-0000-2222").DialString);
        Assert.Equal("0300001111", new AddressEntry("x", "(03) 0000 1111").DialString);
        Assert.Equal("0300001111", new AddressEntry("x", "０３－００００－１１１１").DialString);
        Assert.Equal("*43", new AddressEntry("x", "＊43").DialString);
        Assert.Equal("sip:alice@example.com", new AddressEntry("x", " sip:alice@example.com ").DialString);
    }

    [Theory]
    [InlineData("050-6868-0000", "05068680000")]            // My050 は「-」付きの宛先を 401 で断る
    [InlineData(" 0120-000-001 ", "0120000001")]
    [InlineData("(03) 0000 1111", "0300001111")]
    [InlineData("０３－００００－１１１１", "0300001111")]
    [InlineData("+81-50-6868-0000", "+815068680000")]
    [InlineData("*43", "*43")]
    [InlineData("201", "201")]
    [InlineData("sip:050-6868-0000@example.com", "sip:050-6868-0000@example.com")]   // URI はそのまま
    [InlineData("front-desk", "front-desk")]                // 電話番号に見えない名前は「-」を残す（Kodama の電話機の番号に使える）
    [InlineData("201@192.168.101.10", "201@192.168.101.10")]
    [InlineData("  ", "")]
    public void 手で入れた発信先は_電話番号に見えるものだけ記号を取る(string text, string expected)
    {
        Assert.Equal(expected, AddressBook.ToDestination(text));
    }

    [Fact]
    public void 名前_番号_メモの一部で探せる()
    {
        var book = new AddressBook();
        book.Add("拠点B 代表", "0-0600-00-2222", "大阪");
        book.Add("内線 202", "202");
        book.Add("エコーテスト", "*43", "PBX-A の特番");
        Assert.Equal(3, book.Search("").Count);
        Assert.Equal(3, book.Search(null).Count);
        Assert.Equal(new[] { "拠点B 代表" }, book.Search("拠点").Select(e => e.Name));
        Assert.Equal(new[] { "拠点B 代表" }, book.Search("大阪").Select(e => e.Name));
        Assert.Equal(new[] { "エコーテスト" }, book.Search("pbx").Select(e => e.Name));
        // 番号は「-」を除いて比べる。
        Assert.Equal(new[] { "拠点B 代表" }, book.Search("06000022").Select(e => e.Name));
        Assert.Equal(new[] { "内線 202" }, book.Search("202").Select(e => e.Name));
        Assert.Empty(book.Search("名古屋"));
    }

    [Theory]
    [InlineData("sip:202@192.0.2.10", "内線 202")]
    [InlineData("202", "内線 202")]
    [InlineData("\"202\" <sip:202@192.0.2.10>;tag=abc", "内線 202")]
    [InlineData("sip:0600002222@192.0.2.10", "拠点B 代表")]          // 外線の 0 を付けて登録した番号に、0 の無い着信が一致する
    [InlineData("sip:00600002222@192.0.2.10", "拠点B 代表")]
    [InlineData("sip:0600002222@192.0.2.10;user=phone", "拠点B 代表")]
    [InlineData("sip:alice@example.com", "Alice")]
    [InlineData("<sip:alice@example.com>", "Alice")]
    [InlineData("sip:2022@192.0.2.10", null)]
    [InlineData("sip:600002222@192.0.2.10", null)]                  // 0 を 2 つ取ったものとは一致させない
    [InlineData("sip:bob@example.com", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void 相手のURIから名前を引ける(string? party, string? name)
    {
        var book = new AddressBook();
        book.Add("内線 202", "202");
        book.Add("拠点B 代表", "0-0600-00-2222");
        book.Add("Alice", "sip:alice@example.com");
        Assert.Equal(name, book.Lookup(party)?.Name);
    }

    [Theory]
    [InlineData("sip:0600002222@192.0.2.10", "0600002222")]
    [InlineData("\"x\" <sip:202@192.0.2.10;transport=udp>", "202")]
    [InlineData("sip:192.0.2.10", "sip:192.0.2.10")]
    [InlineData("202", "202")]
    [InlineData(null, "")]
    public void 相手のURIから番号を取り出せる(string? party, string number) =>
        Assert.Equal(number, AddressBook.PartyNumber(party));

    [Fact]
    public void CSVに書いて読み戻せる_カンマや引用符や前後の空白があっても()
    {
        var book = new AddressBook();
        book.Add("山田, 太郎", "03-0000-1111", "\"社長\" 直通");
        book.Add("内線 202", "202");
        var csv = book.Write();
        Assert.StartsWith("名前,番号,メモ\r\n", csv);
        Assert.Contains("\"山田, 太郎\",03-0000-1111,\"\"\"社長\"\" 直通\"", csv);

        var again = new AddressBook();
        Assert.Equal(0, again.Read(csv));
        Assert.Equal(book.Entries, again.Entries);
    }

    [Fact]
    public void CSVの壊れた行は飛ばして数を返す_見出しが無くても読める()
    {
        var book = new AddressBook();
        var skipped = book.Read("内線 201,201\n,202,名前なし\n\n内線 203,203,メモ\n番号なし,\n");
        Assert.Equal(2, skipped);
        Assert.Equal(new[] { "内線 201", "内線 203" }, book.Entries.Select(e => e.Name));
        Assert.Equal("メモ", book.Entries[1].Note);
    }

    [Fact]
    public void ファイルに保存して読み直せる_無いファイルは空()
    {
        var dir = Path.Combine(Path.GetTempPath(), "kodama-addressbook-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "AddressBook.csv");
        try
        {
            var book = new AddressBook();
            Assert.Equal(0, book.Load(path));
            Assert.Empty(book.Entries);

            book.Add("拠点B 代表", "00600002222");
            book.Save(path);
            book.Add("内線 202", "202");
            book.Save(path);                                   // 2 回目は置き換え
            Assert.False(File.Exists(path + ".tmp"));

            var again = new AddressBook();
            Assert.Equal(0, again.Load(path));
            Assert.Equal(book.Entries, again.Entries);
            // Excel で文字化けしないよう、UTF-8 の BOM を付ける。
            var bytes = File.ReadAllBytes(path);
            Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes.Take(3).ToArray());
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }
}
