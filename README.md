# Kodama

Windows で動く SIP のソフトフォン。2 つの使い方を兼ねる。

- **AI 向け**: Asterisk などの PBX の動作確認を自動でするための土台。発信・応答・切断を API から行い、音声が届いたことまで確かめる。
- **人間向け**: ふつうのビジネスフォンのように使う画面（これから作る）。

## 今できること

- 1 つのプロセスに内線（電話機）を何台も立てる。内線ごとに SIP のポート（UDP）を 1 つ持つ。
- 内線同士を直接つないで、発信・応答・切断・取り消し・話し中の応答。
- 音声の確認。内線ごとに違う高さの識別トーンを送り、受けた側でどのトーンかを当てる（誰の音が届いているかが分かる）。
- 受けた RTP の統計（届いた数・抜け・順番の乱れ・ジッタ）と、受けた音の録音（WAV）。
- 保留と解除。保留にした側は保留音（識別トーンとは別の高さ）を送り、保留にされた側は音を止める。
  相手が保留にしたかは、届いた SDP の向きで判断する（両方が保留にしたときも分かる）。
- DTMF（プッシュ信号）の送り受け（RFC 4733 の RTP イベント）。受けた字を順に覚える。
- ブラインド転送（REFER）。頼んだ側は、相手が転送先とつながって通話を引き取ると待ち受けに戻る。
  転送先が出ない・断るときは、元の相手との通話に戻る。
- 回線を 2 本以上持つ内線（`AddExtension("101", lines: 2)`）。通話中の着信は空いている回線で鳴り、
  回線ごとに発信・保留・DTMF ができる。`Extension` の同じ名前のメソッドは、回線 1 への近道。
- 取次ぎ転送（REFER と Replaces）。回線 1 の相手を保留にし、回線 2 で転送先と話してから、相手同士をつなぐ。
- AI から使う MCP サーバー（`src/Kodama.Mcp`。標準入出力）。上のことを、道具として呼べる。
- コマンドで使う `kodama`（`src/Kodama.Cli`）。同じ道具を、1 行のコマンドで呼ぶ（対話・台本・標準入力）。
- PBX（Asterisk など）への登録（REGISTER、ダイジェスト認証）。登録した内線は、番号への発信を PBX に通す。
  テストは、テスト用の小さな PBX（`tests/Kodama.Tests/FakePbx.cs`）を相手にしている。**本物の PBX では、まだ確かめていない。**
- 起きたことの記録と、SIP のやり取りの記録（失敗の原因を追うため）。

## これから

本物の PBX（Asterisk）での確かめ、人間向けの画面。

## 作り

| 場所 | 中身 |
| --- | --- |
| `src/Kodama.Core` | 電話のエンジン（`PhoneEngine`・内線 `Extension`・回線 `Line`）と音声の部品（`Audio/`） |
| `src/Kodama.Mcp` | MCP サーバー（`Program.cs`）と道具（`PhoneTools.cs`） |
| `src/Kodama.Cli` | `kodama` コマンド（`CliApp.cs`・`CommandRunner.cs`） |
| `tests/Kodama.Tests` | 自動テスト。ふつうの流れ・境界・ファズ |
| `tools/check-pii.ps1` | 個人情報がコミット・プッシュに混ざらないかのチェック |

SIP と RTP は [SIPSorcery](https://github.com/sipsorcery-org/sipsorcery) を使う。

## 動かし方

.NET Framework 4.8 で動く（Windows 11 に最初から入っている版。4.8.1 の PC でも動く）。動かす PC に .NET を入れる必要はない。
ビルドには .NET 8 以降の SDK が要る。

```
dotnet test tests/Kodama.Tests
```

.NET 9.0.200 以降の SDK なら、ソリューション（`Kodama.slnx`）を読めるので `dotnet test` だけでよい。

Asterisk は要らない（内線同士を、この PC の中で直接つなぐ）。

## 使い方の例

```csharp
await using var engine = new PhoneEngine();
var a = engine.AddExtension("101");
var b = engine.AddExtension("102");

var dial = a.Dial("102");
await b.WaitForStateAsync(ExtensionState.RingingIn, TimeSpan.FromSeconds(5));
await b.AnswerAsync();
await dial;                                               // 相手が出たら true

await a.WaitToHearAsync(b, TimeSpan.FromSeconds(5));      // b の音が a に届いている
await b.WaitToHearAsync(a, TimeSpan.FromSeconds(5));      // a の音が b に届いている
Console.WriteLine(a.Audio);                               // 統計

await a.HoldAsync();                                      // 保留
await b.WaitForStateAsync(ExtensionState.Held, TimeSpan.FromSeconds(5));
await b.WaitForToneAsync(Tones.HoldHz, TimeSpan.FromSeconds(5));   // b に保留音が聞こえる
await a.ResumeAsync();                                    // 解除

await a.SendDtmfAsync("123#");                            // DTMF
await b.WaitForDtmfAsync("123#", TimeSpan.FromSeconds(5));

await a.HangupAsync();
```

## AI から使う（MCP）

ビルドしてできる `Kodama.Mcp.exe` を、MCP のクライアントに登録する（標準入出力でつなぐ）。Claude Code なら:

```
dotnet build -c Release
claude mcp add kodama -- <このフォルダ>/src/Kodama.Mcp/bin/Release/net48/Kodama.Mcp.exe
```

`--bind アドレス` を付けると、SIP と RTP をそのアドレスで待ち受ける（省けば 127.0.0.1 で、この PC の中だけ）。

| 道具 | すること |
| --- | --- |
| `add_extension`・`remove_extension`・`list_extensions`・`get_status` | 内線を足す・外す・一覧・状態と音声の様子 |
| `dial`・`answer`・`hangup` | 発信・応答・切断 |
| `hold`・`resume` | 保留・解除 |
| `transfer`・`attended_transfer` | ブラインド転送・取次ぎ転送 |
| `send_dtmf`・`wait_for_dtmf` | DTMF を送る・届くのを待つ |
| `wait_for_state`・`wait_for_tone` | 状態になるのを待つ・相手の音が届くのを待つ |
| `get_events`・`get_sip_trace` | 起きたことの記録・SIP のメッセージの記録 |

結果は JSON。待つ道具は、時間切れをエラーにせず `reached: false` で返す。できない頼みは、わけを書いたエラーになる。

### PBX に登録する

```
kodama --bind <この PC の、PBX から見えるアドレス>
kodama> add_extension 6001 server=<PBX のアドレス> password=<パスワード>
kodama> wait_for_registration 6001
kodama> dial 6001 6002
```

- `add_extension` に `server` を付けると、その PBX に登録する。`user` を省けば、内線番号がユーザー名になる。
- パスワードを会話や台本に書きたくなければ、環境変数に入れて `passwordEnv=変数の名前` で渡す。
  パスワードは、道具の答え・記録・SIP の記録のどれにも出ない（SIP には、ダイジェストの計算結果だけが流れる）。
- 登録した内線の「番号への発信」は、このサーバーの内線の番号でも PBX を通る。直接かけるなら `sip:番号@アドレス:ポート`。
- 127.0.0.1 で待ち受けていると、ほかの機械の PBX からは届かない。`--bind` で、PBX から見えるアドレスにする。

## コマンドで使う（kodama）

MCP の道具と同じものを、1 行のコマンドで呼ぶ。内線は、コマンドが動いている間だけある。

```
dotnet run --project src/Kodama.Cli            # 対話（help で一覧、quit で終わる）
kodama -c "add_extension 101; add_extension 102; dial 101 102; wait_for_state 102 RingingIn; answer 102; wait_for_tone 101 fromExtension=102"
kodama -f 台本.txt                              # ファイルの行を順に（# は注釈）
```

引数は、順に並べるか `名前=値` で書く。結果は 1 コマンドにつき 1 行の JSON（失敗は `{"error":"…"}`）。
終了コードは、全部うまくいけば 0、失敗したコマンドがあれば 1（そこで止まる。`--keep-going` で続ける）、使い方の誤りは 2。

## ライブラリとして使う

取次ぎ転送（回線が 2 本の内線で）:

```csharp
var a = engine.AddExtension("101", lines: 2);
// 回線 1 で 102 と通話中 → 保留にして、回線 2 で 103 にかける
await a.Lines[0].HoldAsync();
var consult = a.Lines[1].Dial("103");
// 103 が出て話したら、102 と 103 をつなぐ（a の回線は両方空く）
await a.Lines[0].AttendedTransferAsync(a.Lines[1]);
```

## テストの考え方

- **境界**: 端の値（長さ・ポート・番号の一回り）、順番の違う操作、同時の操作、片付けたあとの操作。
- **ファズ**: でたらめな操作の列、でたらめな文字列、壊れた SIP と RTP のパケット。乱数の種は決めてあり、失敗は再現できる。
  「落ちない・固まらない・そのあとも普通に通話できる」ことを確かめる。
- 失敗したテストの出力には、起きたこと・SIP のやり取り・SIPSorcery のログが残る。

## 個人情報のチェック

コミットの前（pre-commit）とプッシュの前（pre-push）に `tools/check-pii.ps1` が動き、メールアドレス・
ホームフォルダ・例示用でない IP アドレス・電話番号・秘密の値らしいものが見つかると止める。
クローンしたら、フックを有効にする。

```
git config core.hooksPath tools/hooks
```

それ自体が個人情報になる語（名前・会社・ホスト名）は、リポジトリには置かず、手元の
`.git/info/pii-words.txt` に 1 行に 1 つ書く。問題の無い行には `pii-ok` と書けば飛ばす。
