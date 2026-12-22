# Kodama

Windows で動く SIP のソフトフォン。Asterisk などの PBX の試験に使う。使い方は 2 つある。

- **AI・自動試験向け**: 発信・応答・切断・保留・転送・DTMF を API や道具（MCP・コマンド）から行い、音声が相手に届いたことまで確かめる。
- **人間向け**: ふつうのビジネスフォンのように使う画面 `KodamaPhone`。PBX に入るターミナルや、Asterisk の設定の編集画面も同じ窓にある。

電話機ごとに違う高さの「識別トーン」を送るので、受けた側で **誰の音が届いているか** まで分かる。片通話や、転送のあとの音の行き先の誤りも見つけられる。

## できること

**通話**

- 1 つのプロセスに電話機を何台も立てる（電話機ごとに SIP のポートを 1 つ持つ）。電話機同士の直接の通話もできる。
- SIP サーバー（Asterisk などの PBX、ひかり電話の HGW、050 の IP 電話のサーバー）への登録（REGISTER・ダイジェスト認証）と、SIP サーバーを通した発信と着信。
- 発信・応答・切断・取り消し・話し中の応答。
- 保留と解除。保留にした側は保留音を送り、相手が保留にしたかは届いた SDP の向きで分かる。
- DTMF の送り受け（RFC 4733）。
- ブラインド転送（REFER）と取次ぎ転送（REFER と Replaces）。
- 通話を 2 つ以上持てる電話機。通話中の着信は、空いている通話の枠で鳴る。
- BLF（SUBSCRIBE・NOTIFY の dialog イベント）。ほかの内線やパーク保留の置き場のランプ（空き・呼び出し中・使用中）。
- SIP サーバーからの OPTIONS（Asterisk の qualify）への応答。

**音声の確かめ**

- 識別トーンの送り受けと、どの電話機のトーンが届いているかの判定。
- 受けた RTP の統計（届いた数・抜け・順番の乱れ・ジッタ）と、受けた音の録音（WAV）。
- 起きたことの記録と、SIP のやり取りの記録。

**画面（KodamaPhone）**

- 通話キー、テンキー、BLF のランプ、受けている音と送っている音の波形メーター、アドレス帳。
- マイクとスピーカーで話す。「こちらは電話機 … です」と繰り返す音声で試験することもできる。
- 呼出音・話中音・着信音（日本の電話網と同じ音）。
- ターミナル（PowerShell と ssh）、Asterisk の設定ファイルの編集と反映、Claude Code に PBX を調べさせる AI のタブ。

## 動く環境

- 動かすのは Windows 11（.NET Framework 4.8 で動く。Windows 11 に最初から入っている版なので、.NET を入れる必要はない）。x64 と ARM64 で動く。
- ビルドには .NET 8 以降の SDK が要る。画面（KodamaPhone）のビルドは Windows で。
- 試験の相手に Asterisk は要らない。電話機同士を、同じ PC の中で直接つなげる。

## ビルドとテスト

```
dotnet test tests/Kodama.Tests
dotnet build src/Kodama.Phone
```

.NET 9.0.200 以降の SDK なら、ソリューション（`Kodama.slnx`）を読めるので `dotnet test` と `dotnet build` だけでよい。
テストは、電話機同士の直接の通話と、テスト用の小さな PBX（`tests/Kodama.Tests/FakePbx.cs`）を相手にする。

## 使い方

### ライブラリとして

```csharp
await using var engine = new PhoneEngine();
var a = engine.AddPhone("101");
var b = engine.AddPhone("102");

var dial = a.Dial("102");
await b.WaitForStateAsync(CallState.RingingIn, TimeSpan.FromSeconds(5));
await b.AnswerAsync();
await dial;                                               // 相手が出たら true

await a.WaitToHearAsync(b, TimeSpan.FromSeconds(5));      // b の音が a に届いている
await b.WaitToHearAsync(a, TimeSpan.FromSeconds(5));      // a の音が b に届いている
Console.WriteLine(a.Audio);                               // RTP の統計

await a.HoldAsync();                                      // 保留
await b.WaitForStateAsync(CallState.Held, TimeSpan.FromSeconds(5));
await b.WaitForToneAsync(Tones.HoldHz, TimeSpan.FromSeconds(5));   // b に保留音が聞こえる
await a.ResumeAsync();                                    // 解除

await a.SendDtmfAsync("123#");                            // DTMF
await b.WaitForDtmfAsync("123#", TimeSpan.FromSeconds(5));

await a.HangupAsync();
```

取次ぎ転送（通話を 2 つ持てる電話機で）:

```csharp
var a = engine.AddPhone("101", lines: 2);
// 通話 1 で 102 と通話中 → 保留にして、通話 2 で 103 にかける
await a.Lines[0].HoldAsync();
var consult = a.Lines[1].Dial("103");
// 103 が出て話したら、102 と 103 をつなぐ（a の通話は両方空く）
await a.Lines[0].AttendedTransferAsync(a.Lines[1]);
```

### AI から（MCP サーバー）

ビルドしてできる `Kodama.Mcp.exe` を、MCP のクライアントに登録する（標準入出力でつなぐ）。Claude Code なら:

```
dotnet build -c Release
claude mcp add kodama -- <このフォルダ>/src/Kodama.Mcp/bin/Release/net48/Kodama.Mcp.exe
```

`--bind アドレス` を付けると、SIP と RTP をそのアドレスで待ち受ける（省けば 127.0.0.1 で、この PC の中だけ）。

| 道具 | すること |
| --- | --- |
| `add_phone`・`remove_phone`・`list_phones`・`get_status` | 電話機を足す・外す・一覧・状態と音声の様子 |
| `wait_for_registration` | SIP サーバーへの登録が済むのを待つ |
| `dial`・`answer`・`hangup` | 発信・応答・切断 |
| `hold`・`resume` | 保留・解除 |
| `transfer`・`attended_transfer` | ブラインド転送・取次ぎ転送 |
| `send_dtmf`・`wait_for_dtmf` | DTMF を送る・届くのを待つ |
| `wait_for_state`・`wait_for_tone` | 状態になるのを待つ・相手の音が届くのを待つ |
| `add_blf`・`remove_blf`・`wait_for_blf` | BLF キーを足す・外す・ランプが状態になるのを待つ |
| `get_events`・`get_sip_trace` | 起きたことの記録・SIP のメッセージの記録 |

結果は JSON。待つ道具は、時間切れをエラーにせず `reached: false` で返す。できない頼みは、わけを書いたエラーになる。

### コマンドで（kodama）

MCP の道具と同じものを、1 行のコマンドで呼ぶ。電話機は、コマンドが動いている間だけある。

```
dotnet run --project src/Kodama.Cli            # 対話（help で一覧、quit で終わる）
kodama -c "add_phone 101; add_phone 102; dial 101 102; wait_for_state 102 RingingIn; answer 102; wait_for_tone 101 fromPhone=102"
kodama -f 台本.txt                              # ファイルの行を順に（# は注釈）
```

引数は、順に並べるか `名前=値` で書く。結果は 1 コマンドにつき 1 行の JSON（失敗は `{"error":"…"}`）。
終了コードは、全部うまくいけば 0、失敗したコマンドがあれば 1（そこで止まる。`--keep-going` で続ける）、使い方の誤りは 2。

SIP サーバーに登録するとき:

```
kodama --bind <この PC の、SIP サーバーから見えるアドレス>
kodama> add_phone 6001 server=<SIP サーバーのアドレス> password=<パスワード>
kodama> wait_for_registration 6001
kodama> dial 6001 6002
```

- `user` を省けば、電話機の番号がユーザー名になる。
- パスワードを会話や台本に書きたくなければ、環境変数に入れて `passwordEnv=変数の名前` で渡す。
  パスワードは、道具の答え・記録・SIP の記録のどれにも出ない（SIP には、ダイジェストの計算結果だけが流れる）。
- 登録した電話機の「番号への発信」は SIP サーバーを通る。直接かけるなら `sip:番号@アドレス:ポート`。
- 127.0.0.1 で待ち受けていると、ほかの機械の SIP サーバーからは届かない。`--bind` で、SIP サーバーから見えるアドレスにする。

### 画面で（KodamaPhone）

```
dotnet build src/Kodama.Phone
src\Kodama.Phone\bin\Debug\net48\KodamaPhone.exe
```

左で電話機を足して選ぶと、右の「電話機」のタブがその電話機の操作画面になる。
SIP サーバーに登録するときは、上の「待ち受けるアドレス」を SIP サーバーから見えるアドレスにしてから電話機を足す。
足した電話機とアドレス帳は `%APPDATA%\Kodama` に残り、次に起動したときに自動で足し直す。

詳しい使い方は [docs/KodamaPhone.md](docs/KodamaPhone.md)。

## 試験環境

Asterisk 20 の PBX・ひかり電話の HGW の代わり・電話会社の網の代わりを仮想マシンで組み、2 拠点間の通話を試す環境を [lab/](lab/README.md) に置いている。
本物では、050 の IP 電話（My050）への登録と発信、この試験環境での登録・BLF・パーク保留・拠点をまたいだ通話を確かめた。

## 用語

言葉は、Asterisk・SIP・ビジネスフォンで使うものに揃える。

| Kodama の言葉 | 意味 | Asterisk・SIP での呼び方 |
| --- | --- | --- |
| 電話機（`Phone`） | SIP の端末 1 台。自分の SIP のポートを 1 つ持つ | SIP の UA（ユーザーエージェント）。PBX の側では、その設定が endpoint（`pjsip.conf`） |
| 電話機の番号 | Kodama の中で電話機を呼ぶ名前。電話機同士で直接かけるときの宛先 | URI のユーザー部（`sip:101@…` の `101`） |
| 通話（`Line`） | 電話機 1 台が同時に持てる通話の枠の 1 つ。話している通話も保留中の通話も 1 つと数え、通話 1・通話 2 と呼ぶ | 決まった呼び名は無い（SIP 電話機では call appearance・ライン）。Asterisk の channel とは別 |
| SIP サーバー（`server`） | 電話機が登録（REGISTER）し、発信を頼む先。箱ではなく役目の名前 | SIP の registrar・proxy。Asterisk なら PBX 自身、ひかり電話なら HGW、My050 なら電話会社のサーバー |
| ユーザー名（`user`） | SIP サーバーに登録するときの名前。省けば電話機の番号 | 登録の AOR・認証のユーザー名（`pjsip.conf` の aor・auth） |
| BLF キー（`BlfKey`） | ほかの内線やパーク保留の置き場の様子を、ランプで見せるキー。状態は空き（Idle）・呼び出し中（Ringing）・使用中（InUse） | SUBSCRIBE と NOTIFY の dialog イベント（RFC 4235）。Asterisk では、見張られる番号の hint |
| 内線・内線番号 | PBX が決めて管理する、社内だけで通じる短い番号。Kodama 自身は持たない | ダイヤルプランの extension（`extensions.conf` の `exten => 201,…`） |

Kodama の電話機は、PBX に登録して、ダイヤルプランで内線番号に結び付けられたときに、はじめて会社の意味の「内線」になる。
「回線」は電話会社とのつながり（外線の契約）、「チャネル」はその回線で同時に話せる数のことなので、Kodama の通話の枠には使わない。

## 作り

| 場所 | 中身 |
| --- | --- |
| `src/Kodama.Core` | 電話のエンジン（`PhoneEngine`・電話機 `Phone`・通話 `Line`）と音声の部品（`Audio/`） |
| `src/Kodama.Mcp` | MCP サーバー（`Program.cs`）と道具（`PhoneTools.cs`） |
| `src/Kodama.Cli` | `kodama` コマンド（`CliApp.cs`・`CommandRunner.cs`） |
| `src/Kodama.Phone` | 画面 `KodamaPhone`（WPF）。ターミナルのタブ（`Terminal/`・`ConPty/`）は、同じ作者の Tsuzuri から写したもの |
| `tests/Kodama.Tests` | 自動テスト。ふつうの流れ・境界・ファズ |
| `lab/` | 試験環境（Asterisk の設定のひな形と、組み立ての台本） |
| `tools/` | 個人情報のチェック（`check-pii.ps1`）と、KodamaPhone の起動用のアプリ（`win-launcher.ps1`） |

## テストの考え方

- **境界**: 端の値（長さ・ポート・番号の一回り）、順番の違う操作、同時の操作、片付けたあとの操作。
- **ファズ**: でたらめな操作の列、でたらめな文字列、壊れた SIP と RTP のパケット。乱数の種は決めてあり、失敗は再現できる。
  「落ちない・固まらない・そのあとも普通に通話できる」ことを確かめる。
- 失敗したテストの出力には、起きたこと・SIP のやり取り・SIPSorcery のログが残る。

## 個人情報のチェック

コミットの前（pre-commit）とプッシュの前（pre-push）に `tools/check-pii.ps1` が動き、メールアドレス・ホームフォルダ・
例示用でない IP アドレス・電話番号・秘密の値らしいものが見つかると止める。クローンしたら、フックを有効にする。

```
git config core.hooksPath tools/hooks
```

- Windows では Windows PowerShell で動く。Mac と Linux では `pwsh` が要る（`dotnet tool install --global PowerShell` で入る）。
- それ自体が個人情報になる語（名前・会社・ホスト名）は、リポジトリには置かず、手元の `.git/info/pii-words.txt` に 1 行に 1 つ書く。
- 個人情報ではないと分かっている値（試験環境のアドレス、作り物の電話番号）と、調べないファイル（よそから持ってきたもの）は `tools/pii-allow.txt` に書く。
  1 行だけのことなら、その行に `pii-ok` と書けば飛ばす。

## 使っている部品

| 部品 | 使い道 | ライセンス |
| --- | --- | --- |
| [SIPSorcery](https://github.com/sipsorcery-org/sipsorcery) | SIP と RTP | BSD 3-Clause と追加の利用制限（配布元の LICENSE.md） |
| [NAudio](https://github.com/naudio/NAudio) | マイクとスピーカー | MIT |
| [xterm.js](https://github.com/xtermjs/xterm.js) | ターミナルの描画（`src/Kodama.Phone/Terminal/LICENSE-xterm.txt`） | MIT |
| [ConPTY](https://github.com/microsoft/terminal)（conpty.dll・OpenConsole.exe） | ターミナルと PowerShell をつなぐ（`src/Kodama.Phone/ConPty/LICENSE.txt`） | MIT |
| [WebView2](https://learn.microsoft.com/microsoft-edge/webview2/) | ターミナルのページを表示する | Microsoft のライセンス |
| [SSH.NET](https://github.com/sshnet/SSH.NET) | Asterisk の設定のタブの ssh | MIT |
| [AvalonEdit](https://github.com/icsharpcode/AvalonEdit) | 設定ファイルの編集欄 | MIT |

## ライセンス

MIT（[LICENSE](LICENSE)）。使っている部品は、それぞれのライセンスに従う（上の表）。
