# Gua Playtest 0.1.0-dev の使い方

この開発版では、ゲームが公開した UI を操作し、期待した状態になったかをゲーム外の Runner が判定します。この例の期待値は「Start を 1 回押すと Loading flight... が表示される」です。Windows だけで試す場合は台本を使います。モデルの契約や API キーは不要です。[Linux で Codex に探索させる場合](#linux-x64-で-codex-を明示して探索する)も、候補の試行・採用と正式再生は Windows で行います。

対話端末で `gua-playtest` を起動すると、ゲームの登録から実行まで番号で選べます。
登録後は `gua-playtest run` で選択中の設定を呼び出せます。自動実行には `gua-playtest run <登録名> --non-interactive --json` を使います。
実行方法は `gua-playtest run --help`、全コマンドは `gua-playtest --help-all` で確認できます。

## 導入

配布元から対象 OS の成果物と `SHA256SUMS` を取得します。配布元を確認し、展開・導入前に `Get-FileHash -Algorithm SHA256` または `sha256sum` で使用する ZIP・nupkg の値を照合してください。版が同じでも開発ビルドごとに内容は異なります。

- **ZIP** は `gua-playtest.zip` を空のディレクトリに展開します。ランタイムを含みます。Unix 系で実行権がない場合は展開した `Gua.Playtest.Cli` に `chmod +x` を適用します。展開時の `SHA256SUMS` は同梱ファイルの照合用です。
- **.NET Tool** は .NET 10 SDK で導入します。実行には .NET 10 と ASP.NET Core 10 のランタイムが必要です。下の例では配布された nupkg が `./feed` にあります。開発版を試すときは新しいインストール先と、この feed だけを指定した NuGet 設定を使います。
- **ライブラリ** は同じ版の `Gua.Playtest.Core`、`.Runner`、`.GuaIntegration`、`.Planners.Codex`、`.Planners.Live` を必要に応じて NuGet から参照します。開発用 feed の外部依存物は NuGet から別途復元します。Analysis は CLI に含まれています。公開レジストリへの Playtest 登録は前提にしません。

以下は PowerShell 7 です。ZIP と Tool のどちらか一方で `$cli` と `$guide` を用意します。どちらも同じ `gua-playtest` コマンドを実行します。

```powershell
# ZIP を ./playtest に展開した場合
$ErrorActionPreference = 'Stop'
$cli = (Resolve-Path ./playtest/Gua.Playtest.Cli.exe).Path
$guide = (Resolve-Path ./playtest/guide).Path
```

```powershell
# Tool をローカルに導入する場合
$ErrorActionPreference = 'Stop'
$feed = (Resolve-Path ./feed).Path
$source = [Security.SecurityElement]::Escape($feed)
"<configuration><packageSources><clear/><add key='local' value='$source'/></packageSources></configuration>" |
    Set-Content ./NuGet.local.config -Encoding utf8NoBOM
$previousCache = $env:NUGET_PACKAGES
try {
    $env:NUGET_PACKAGES = (New-Item -ItemType Directory ./tool-cache).FullName
    dotnet tool install Gua.Playtest.Cli --version 0.1.0-dev --tool-path ./tool --configfile ./NuGet.local.config
    if ($LASTEXITCODE) { throw 'Tool install failed' }
} finally { $env:NUGET_PACKAGES = $previousCache }
$cli = (Resolve-Path ./tool/gua-playtest.exe).Path
$guide = (Get-ChildItem ./tool/.store -Force -Recurse -Directory -Filter guide | Select-Object -First 1).FullName
```

Unix 系では両方のコマンド名から `.exe` を省きます。検証と閲覧はゲームも Codex も使いません。サンプルの配布元は読み取り専用として扱い、自分だけがアクセスできる新しい作業場所にコピーします。

```powershell
& $cli --version
& $cli doctor --native
if ($LASTEXITCODE) { throw 'Check native runtime, manifests and RID' }
$root = (New-Item -ItemType Directory ./flight).FullName
Copy-Item -LiteralPath "$guide/sample" -Destination "$root/input" -Recurse
$scenario = "$root/input/scenario.json"
$environment = "$root/input/environment.json"
& $cli validate --allow-root $root --project "$root/input/playtest.json"
if ($LASTEXITCODE) { throw 'Invalid input' }
& $cli format --check --allow-root $root $scenario
if ($LASTEXITCODE) { throw 'Check formatting' }
```

`doctor --native` はネイティブライブラリ、ABI、プロトコル、ビルド識別子と埋め込み Viewer の照合です。ゲームの接続確認は別途行います。`validate` はオフラインで、Gua ネイティブがなくても使えます。`validate --watch --allow-root $root $scenario` は Ctrl+C まで再検証します。通知は `--jsonl` で読み、各 snapshot で診断を全置換します。通常の `--json` は単発専用です。`format --write` は明示した Scenario / Environment のみを整形します。改行・空白・コメントでもファイルの SHA-256 が変わり、古い固定参照や試行証拠は再利用できません。Plan や Run は自動更新されません。

## Windows でサンプルを準備する

起動例には Windows x64、Godot 4.7 通常版と [Gua 1.5.5 の Windows プラグイン](https://github.com/gua-project/gua/releases/tag/gua-v1.5.5) を使います。`gua-godot-plugin-windows-v1.5.5.zip` を照合して展開し、次の 2 つのパスを合わせてください。コンソールラッパーはプロセス ID が異なるため使いません。ゲームの追加アセットやソースのチェックアウト、エディターの import は不要です。

```powershell
$godot = (Resolve-Path ./Godot_v4.7-stable_win64.exe).Path
$plugin = (Resolve-Path ./plugin/addons).Path
$game = "$root/input/game"
Copy-Item -LiteralPath $plugin -Destination $game -Recurse
New-Item -ItemType Directory "$game/.godot" | Out-Null
Set-Content "$game/.godot/extension_list.cfg" 'res://addons/gua/gua.gdextension' -Encoding utf8NoBOM
$hash = (Get-FileHash -LiteralPath $godot -Algorithm SHA256).Hash.ToLowerInvariant()
$settings = Get-Content -Raw -LiteralPath $environment | ConvertFrom-Json
$settings.buildId = "sha256-$hash"
$settings.connection.endpoint = 'ws://127.0.0.1:8765'
$settings | ConvertTo-Json -Depth 32 | Set-Content -LiteralPath $environment -Encoding utf8NoBOM
& $cli validate --allow-root $root --project "$root/input/playtest.json"
if ($LASTEXITCODE) { throw 'Invalid environment' }
$runs = (New-Item -ItemType Directory "$root/runs").FullName
$plans = "$root/plans"
$save = (New-Item -ItemType Directory "$root/save").FullName
$launch = @('--environment',$environment,'--allow-root',$root,'--allow-root',(Split-Path $godot -Parent),
    '--executable',$godot,'--executable-sha256',$hash,'--working-directory',$game,'--output-root',$runs,
    '--child-env',"APPDATA=$save",'--argument','--headless','--argument','--log-file','--argument',"$root/play.log")
function Save-FlightLog([string]$step) {
    $lines = @(Get-Content -LiteralPath "$root/play.log" | Where-Object { $_ -ceq 'Start pressed. Loading flight.' })
    if ($lines.Count -ne 1) { throw "Check Start in $step" }
    Rename-Item -LiteralPath "$root/play.log" -NewName "$step.log"
}
```

ポートが使用中なら空いているループバックのポートに変更して再検証します。`buildId` は起動 EXE の SHA-256 です。プロジェクトやアドオンのバイト列までは識別しません。これらの組み合わせも固定して記録してください。例は永続セーブを使いません。

## 探索して記録を確認する

```powershell
$explore = & $cli run --mode scripted --json --scenario $scenario --target-id start @launch | ConvertFrom-Json
if ($LASTEXITCODE -or !$explore.details.postProcessingComplete -or
    $explore.details.recordingState -ne 'Saved' -or $explore.details.recordedActions -ne 1) { throw 'Check Explore' }
Save-FlightLog explore
$run = $explore.details.artifactDirectory
& $cli report --allow-root $root --run $run --output "$root/explore.html"
if ($LASTEXITCODE) { throw 'Check saved Run' }
```

`explore.html` を手元のブラウザで開き、Goal、主結果、後処理、成果物の保存状態を確認します。操作の内訳は `$run/primary.json` の `dispatches` で確認します。ここでは `targetId` が `start`、`actionId` が `click` の 1 件です。`explore.log` のゲーム側の印字とも照合します。`completion.json` の Trace と Recording について、入口のファイルと `additionalFiles` の SHA-256 を照合してください。後述のダッシュボードから保存済みの Trace を開けます。Gua が Trace・Recording と Viewer を提供し、Playtest が Scenario の期待値、実行権限、判定と Plan の採用を管理します。動画と Recording は別物です。

## 候補を作り、AI なしで試す

```powershell
$candidate = & $cli plan create --json --managed-root $plans --allow-root $root --scenario $scenario --from-run $run --timing conditionSynchronized | ConvertFrom-Json
if ($LASTEXITCODE) { throw 'Candidate creation failed' }
$plan = @('--managed-root',$plans,'--plan',$candidate.details.plan)
& $cli plan review @plan
if ($LASTEXITCODE) { throw 'Check candidate' }
```

対象・期待値・操作列・タイミングを確認してから、未採用候補の試行を明示します。`--allow-candidate` はこの試行に限ります。

```powershell
$trial = & $cli replay --json @plan @launch --allow-candidate | ConvertFrom-Json
if ($LASTEXITCODE -or $trial.details.trialState -ne 'Saved' -or !$trial.details.progress.planCompleted -or
    !$trial.details.progress.goalVerified -or !$trial.details.postProcessingComplete) { throw 'Incomplete trial' }
Save-FlightLog trial
$id = $trial.details.trialId
& $cli plan review @plan --trial $id
if ($LASTEXITCODE) { throw 'Check trial' }
```

## 明示的に採用し、新しい Run で再生する

試行の Run ID、Plan と入力のハッシュ、完走、期待値に納得した場合だけ実行します。Goal が変わった場合は候補作成からやり直します。Replay は AI に問い合わせず、失敗しても Explore に切り替えません。

```powershell
& $cli plan accept @plan --trial $id --approve --approve-expectations
if ($LASTEXITCODE) { throw 'Adoption refused' }
$replay = & $cli replay --json @plan @launch | ConvertFrom-Json
if ($LASTEXITCODE -or !$replay.details.acceptedAtStart -or $replay.details.runId -eq $trial.details.runId -or
    $replay.details.planSha256 -ne $trial.details.planSha256 -or !$replay.details.progress.planCompleted -or
    !$replay.details.progress.goalVerified -or !$replay.details.postProcessingComplete) { throw 'Check Replay' }
Save-FlightLog replay
& $cli report --allow-root $root --run $replay.details.artifactDirectory
if ($LASTEXITCODE) { throw 'Check Replay report' }
```

`explore.log`、`trial.log`、`replay.log` にはゲーム側の Start メッセージがそれぞれ 1 行残ります。CLI の成功、ボタンの実行完了、ゲーム側の操作回数、`loading.visible` の成立を別々に確認できます。正式な試行の照合には `& $cli plan review @plan --json` を使い、`acceptedTrialId`、`acceptedRunId` を最初の試行と照合します。

## 保存した 3 回の結果を比べる

ゲームを終了したまま、同じ PowerShell セッションで実行します。サンプルの定義を登録し、Run ごとのディレクトリだけが入った保存先を指定します。空いているポートを選んでください。

```powershell
$registry = "$root/input/registry.json"
@{
    kind='scenarioRegistry'; schemaVersion=1; registryId='flight'; artifactRoots=@('.')
    scenarios=@(@{
        scenarioId='sample.start'; definitionVersion='v1'
        file=@{path='scenario.json'; sha256=(Get-FileHash -LiteralPath $scenario -Algorithm SHA256).Hash.ToLowerInvariant()}
    })
} | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $registry -Encoding utf8NoBOM
& $cli validate --allow-root $root $registry
if ($LASTEXITCODE) { throw 'Invalid registry' }
& $cli dashboard --registry $registry --artifact-root $runs --allow-root $root --port 9000
```

表示された `http://127.0.0.1:9000/` を手元のブラウザで開きます。ビルドと実効 Environment の組み合わせを選びます。ビルドは `$settings.buildId`、実効 Environment は `$replay.details.effectiveEnvironmentSha256` です。後者は設定ファイル自体のハッシュとは異なる場合があります。

- 「ゲーム開始」の最新結果から Run ID を開き、Goal と後処理を確認します。「履歴」では探索、試行、正式再生の各 ID と照合し、詳細から保存済み Trace の Viewer を開きます。欠損や省略のときは保存状態と参照先を確認します。
- 「未実行」は選択した対象と現在の定義に一致する Run がない場合です。定義変更前や別ビルドの結果は履歴に残ります。識別不明の記録は「すべての Run」で確認します。読み取れない Run があれば最新と未実行の判定を保留します。
- `Passed` でも必須後処理が未完了なら終了 11 です。保存・後片付けの失敗理由を確認します。ファイルの変更後は「再読み込み」を使い、閲覧を終えたら PowerShell で Ctrl+C を押します。

## コマンドを選ぶ

| 目的 | 必要なもの | 成功が示す範囲 |
| --- | --- | --- |
| `validate`、`format` | 許可ルート内の文書と固定参照。カタログはローカル保存分だけ | 構文・型・静的な契約。ゲームへの接続や ID の実在は別に確認 |
| `report`、`dashboard` | 保存 Run、関連ファイル、HTML 閲覧用のブラウザ。Dashboard には登録一覧と成果物ルートも用意 | 読み取りと表示。失敗 Run も閲覧可能。ゲーム、Codex、ソース、Node、Web ビルドは不要 |
| `replay` | 対応するゲーム、Gua native、固定した Scenario / Recording / Plan、Environment、実行権限 | 操作の完走と Goal を別に評価。試行と採用後の実行ともに Codex 不要 |
| `run --mode scripted` | 上記のゲーム・接続環境と明示した Player UI。Plan は不要 | 1 回の台本クリックと公式 Recording。本書の候補作成に使用 |
| `run --planner-script` | Windows のゲーム、許可した操作と公開観測、有限の予算、台本 | 複数判断の台本探索。無指定では実ゲーム用の Planner を自動選択しない |
| `run --provider` | Player と明示した提案元。台本・Live は Windows。Live には映像共有と課金の同意、標準入力からの認証も必要 | `scripted` は台本。`codex` は Linux x64 のみ。下記の明示同意が必要。自動インストール・他方式への切替はしない |

### ゲーム、接続と権限

- **ゲーム作者**は開発用 Gua で必要な UI ID、型、許可する操作とプロファイルを公開します。`Player` はプレイヤーに見せてよい情報に絞り、`Debug` の追加情報は信頼した検証用に限ります。判定用の非公開情報、Setup、内部制御を Planner に渡しません。`Player` の指定でゲーム側の公開上限や remote OFF は変更できません。
- **実行者**は信頼できる起動物、保存先、操作 ID、読取項目、時間・操作数を指定します。`launch` は自分で起動したプロセスを所有し、終了時に回収します。上の例はローカルの IPv4 ループバックで、EXE のハッシュ、待受プロセスの所有者と接続先を検査します。共有キーによる LAN 認証は使いません。ゲームを実行する OS アカウントやネットワークは隔離されないため、無関係な秘密を含まない環境で実行します。
- **起動済みゲームへの接続**は対応コマンドで `--network-profile` を使います。開発用 Network モードでゲームは UI に `playtest-build.<buildId>` を 1 つだけ公開します。端末 UUID `device`、接続先 `endpoint`、隔離した LAN かどうかを示す `trustedIsolatedLan` と実ビルド `build` をローカルプロファイルに設定します。`ws` は信頼した隔離網に限り、通常は `wss` を使います。端末ごとに小文字の 16 進数 64 桁の共有キーを発行し、`runtime-network store-key --profile <絶対パス>` の標準入力から登録します。Windows はパイプ入力で資格情報マネージャー、macOS はキーチェーンを使います。`runtime-network observe --profile <絶対パス>` で認証・ビルドを確認し、Environment の `connection.endpoint` と `buildId` を合わせ、`connection.credential` は省略します。`attach` で借りたプロセスを終了・リセットしません。画面の前面化、初期状態の復元、テスト用セーブの分離は端末側の責任です。
- **Setup** は開始時に必要な状態を宣言します。利用するコマンドで対応する条件と読み取りを許可します。条件を確かめられない場合はプレイを開始しません。開始前のロードには別途承認した手順が必要です。`current` や接続のリセットはセーブの復元を保証しません。

### 保存と公開

`secretKey` は参照名です。対応する Plan 操作と Windows 直接起動 Replay では `--secret-env <参照名>=<環境変数名>` で必要なものだけを解決します。秘密値を文書、コマンドライン、公開 UI、ログに記入しません。`.plan-authority` を含む管理ルートは実行者だけが読めるようにし、外部へ渡しません。候補、試行証拠、採用記録の手作業による書換えは避けてください。

Run の `run.json` には版、設定、入力の識別情報、`primary.json` には判定根拠、`result.json` には主結果と後処理、`completion.json` には Goal の確認と成果物の保存状態が残ります。Trace は `trace.captureMode`、`savePolicy` と容量制限に従います。`Saved` のファイル名と SHA-256 を確認し、参照先も一緒に保管します。省略、未実施、欠損、保存失敗は区別します。記録の保管期間と削除は管理者が決めてください。

Screenshot や動画の画素には個人情報や秘密が映る可能性があります。テキストの秘匿処理だけでは保護できません。上の例では録画・外部送信を指定していません。共有前に画像、添付、HTML、ゲーム出力も確認します。ローカルの録画、Cloud への転送、外部 AI への画面共有・課金は個別に承認します。公開画面を送る GPT-Live はこの Recording 作成手順には使えません。

### 結果と中断

通常の `--json` は 1 件を返します。Run では `status` と `code` が主結果と理由、`details.postProcessingComplete` と `details.postProcessing` が後処理を示します。`report` の終了 0 は読み出しの成功です。`validate` の終了 2 には入力の不正や許可範囲外、`format --check` の終了 2 には要整形も含みます。

| Run の終了 | 判断 |
| --- | --- |
| 0 | `Passed` かつ必須後処理が完了 |
| 1 | `Failed`。失敗条件、操作失敗、探索限界などの理由を確認 |
| 2 | `Invalid`。入力・権限・実行前提を確認 |
| 3 / 4 | `TimedOut` / `Aborted`。期限、中断要求、残った資源を確認 |
| 5 | `Unverified`。例えば success 条件のない目的だけの探索。CI の成功に数えない |
| 10 | Runner エラー |
| 11 | 主結果は `Passed` で、保存や入力解除など必須後処理が未完了 |
| 12 | 送信指定時に元の終了 0 かつ送信未完了。Run と送信結果を別々に確認 |

観測が欠けたときの `Unknown` は真偽を決められない状態です。欠損を不一致の証拠にしたり、success があるのに `Unverified` で済ませたりしません。`primary.json` の `result.cause` で `phase`、`origin`、`reason` を調べます。`PlannerOutputInvalid` や `PlannerTimeout` は提案側に原因がある場合の例です。提案やクリックの完了だけでは Goal は成立しません。

Ctrl+C の後は停止、入力解除、保存と所有プロセスの回収を待ちます。コマンドの中断は終了 4 です。すでに確定した主結果は維持され、後処理の失敗は別に残ります。例えば `Failed` と `ArtifactFailed` の組合せは終了 1 です。再実行の前に残存入力、端末の予約、保存先の空き容量を確認してください。

## 動作の確認範囲

この開発版の配布候補は 4 RID です。`CI` は同じコミットと RID の `foundation` ジョブが成功し、`evidence.json` で実行を確認できた範囲に限ります。空欄や他の版の記録から対応を推定しないでください。実ゲームの欄は配布サンプルと、認証用のビルド表示と待受を追加した検証用コピーで確認した経路です。

| RID | ZIP / Tool / NuGet | native・schema・Viewer | ゲーム起動 | 起動済みへの接続 | 描画 / headless | Planner |
| --- | --- | --- | --- | --- | --- | --- |
| win-x64 | Windows x64 で実行 | 実行・Chromium で閲覧 | Godot 4.7 | 認証付きループバックで `run --mode click` | 接続時に OpenGL 描画 / 起動・接続で headless | Player の台本 |
| linux-x64 | WSL2 Ubuntu 26.04 で実行 | 同環境で照合・HTML 生成 | Codex 探索で Godot 4.7 | 未対応 | headless のみ | Codex 0.150.1 |
| osx-x64 | CI | CI で照合 | ローカル起動は未対応 | 未確認 | 両方未確認 | 未確認 |
| osx-arm64 | CI | CI で照合 | ローカル起動は未対応 | 未確認 | 両方未確認 | 未確認 |

表の RID は CLI を動かす側です。Linux と macOS で `run --mode scripted` や `replay` によるローカル起動を指定すると、`WindowsRuntimeRequired` で終了します。Linux では `run --mode click --network-profile` も同じ理由で拒否します。いずれも終了コードは 2 です。

Windows の起動例は通常版の headless です。起動済みゲームでは ZIP で headless、Tool で OpenGL のフレーム変化と終了後のプロセス生存を確認しました。Windows の ZIP と Tool から同じ PC の WSL2 上で動く Linux 版 Godot 4.7 にも認証付きで接続し、`run --mode click` で Start 操作と Goal を確認しました。別の端末、実 LAN や iOS は未確認です。

CLI とライブラリは `0.1.0-dev`、実行時の Gua は `1.5.5`（ABI 1、protocol 2、`f2800d9167b0784383bda32759ee6103a55cbec0`）です。`doctor --native` は 3 つの native ライブラリと manifest、Core / Runtime の版、`GuaDistribution.ViewerMetadata` の参照元を照合します。任意の別版を混ぜず、欠損時は一式を再展開します。`run.json` の `versions` と配布物の SHA-256 を実行記録に添えてください。

`AT-PACK-003/004` は導入と非対応時の拒否、`AT-PACK-005` は上表の各経路、`AT-PACK-006` はこの手順に対応します。[#17](https://github.com/gua-project/gua-playtest/issues/17) は資料 ID P-17、[#18](https://github.com/gua-project/gua-playtest/issues/18) は P-16 です。OPEN-12 の名称はこの版の CLI、フィールド名、理由コードに限定します。実モデルで確認したのは下記の Linux x64 サンプルです。ほかの構成の隔離と互換性（OPEN-09/11）、公開版の名称とリリース判定は未確定です。

## Linux x64 で Codex を明示して探索する

`run --json` の `details.codexUsage` に、Run 内の入力・出力・合計トークン数（`inputTokens`、`outputTokens`、`totalTokens`）が表示されます。判断が 0 件、1 件でも計測不能、または集計範囲を超えた場合は `null` です。失敗した判断も計測できれば含みます。これはローカルの診断値で、請求額は示しません。

この手順は任意です。OpenAI API へ Player の公開観測、操作定義、目標、公開 Checkpoint、判断履歴などを送信し、料金が発生します。送信を許可できるゲームだけで実行してください。画像は共有しません。外部送信と課金の両方に同意する場合だけ、次のコマンドを実行します。回数制限は料金上限を保証しません。

WSL2 Ubuntu 26.04 x64 で、Godot 4.7 通常版、Gua 1.5.5、Codex 0.150.1 を使います。ホストに `/usr/bin/bwrap` と利用可能なユーザー名前空間、読み取り可能な procfs が必要です。Codex は `@openai/codex@0.150.1-linux-x64` の `vendor/x86_64-unknown-linux-musl/bin/codex` を別に用意します。SHA-256 は `abf1bb1643a79f73aa78ee627e111e02d4f8c98f25813a0cf6ce277709664386` です。起動時に私有コピーを検証します。別の版や非隔離実行には切り替えません。ゲーム自体は隔離されないため、信頼する実行ファイルとプロジェクトを使います。

1. Linux の私有ディレクトリに同梱の `sample` をコピーし、そのコピーをカレントディレクトリにします。Gua 1.5.5 の `gua-godot-addon-v1.5.5.zip` の `addons` を `game` に置きます。`game/.godot/extension_list.cfg` に `res://addons/gua/gua.gdextension` を 1 行だけ書きます。
2. `scenario.json` のトップレベルに次の `checkpoints` を追加します。公開してよい名前と ID を使います。Goal と停滞判定に使う Checkpoint が必要です。クリック対象は 1～16 個で、各 ID の `visible` と `enabled` の読取許可が必要です。

```json
{"checkpoints":[{"id":"loading","name":"Loading screen","condition":{"kind":"assertion","read":{"target":{"source":"ui","selector":{"id":{"value":"loading"}}},"region":"standard","field":"visible","valueType":{"type":"bool"}},"quantifier":"one","operator":"equals","expected":{"type":"bool","value":true}},"exposeToPlanner":true,"useForStagnation":true}]}
```

3. `environment.json` の `buildId` を `sha256-` と Linux 版 Godot の SHA-256 小文字の連結にします。接続先は空いている `ws://127.0.0.1:ポート`、Player、実時間のみです。`limits` の `maxActions`、`maxDecisions`、`recoveryDecisionLimit` を各 1、`plannerTimeoutMilliseconds` を 20000、`maxObservationBytes` を 32768 にします。
4. `CLI`、`GODOT`、`CODEX` にそれぞれ CLI、Godot、Codex の絶対パスを設定します。秘密管理機能からホストにだけ `CODEX_API_KEY` を渡します。キーをコマンド引数や設定ファイルに書かないでください。

```bash
(
umask 077
mkdir runs || exit 1
digest=$(sha256sum < "$GODOT") || exit 1
printf '%s\n' "${digest%% *}" > godot.sha256 || exit 1
"$CLI" validate --allow-root "$PWD" --project "$PWD/playtest.json" || exit 1
"$CLI" run --json --provider codex --target-id start \
  --codex-executable "$CODEX" --codex-model gpt-5.4-mini \
  --allow-external-api yes --accept-charges yes \
  --allow-root "$PWD" --allow-root "$(dirname "$GODOT")" \
  --scenario "$PWD/scenario.json" --environment "$PWD/environment.json" \
  --executable "$GODOT" --executable-sha256 "$(cat godot.sha256)" \
  --working-directory "$PWD/game" --output-root "$PWD/runs" \
  --argument --headless --argument --log-file --argument "$PWD/explore.log" > explore.json
status=$?
cat explore.json
echo "run exit $status"
exit "$status"
)
```

`CodexRuntimeUnavailable` は対象外の OS・構成や実行ファイル指定の不足、`CodexConsentRequired` は同意不足、`CodexCredentialUnavailable` は鍵の不足や形式不正、準備段階の `PlannerUnavailable` は固定版や隔離起動などの確認失敗を示します。いずれも他の提案元へ切り替えません。接続先が起動したプロセスのループバック待受であることも検査します。

`run.json` の実効設定の `requiredCodexVersion` は要求版です。接続確認後の実使用版は Trace の `runner.preparation` と CLI の `details.preparation.codexVersion` で確認します。

有効な最大操作数が 1 のときだけ、選ばれたクリックを公式 Recording に記録します。終了 0 で `Passed / GoalSatisfied`、`recordingState` が `Saved`、判断と操作が各 1 回であることを確認します。モデルの応答は毎回同じとは限りません。失敗や未保存の場合はここで止め、結果を調べてください。再実行には再び料金が発生します。

### Codex の記録を Windows に渡す

Linux 側の `scenario.json`、`godot.sha256`、`explore.json`、`explore.log`、`runs` ディレクトリ全体（隠しファイルを含む）を、Windows の作業場所の `./linux` にバイナリのままコピーします。文字コードや改行を変えないでください。自分で実行した信頼できる記録だけを使い、パスやゲームの情報を含むコピーを非公開に保ちます。API キー、Codex の設定、Linux の実行ファイルは不要です。

Windows では同じ版の配布物を使い、新しい作業場所で「導入」から「Windows でサンプルを準備する」まで進みます。「探索して記録を確認する」の台本実行を次の操作に置き換えます。Linux の Scenario を使い、Environment は Windows 用のままにします。

```powershell
$linux = (Resolve-Path ./linux).Path
$linuxHash = (Get-Content -LiteralPath "$linux/godot.sha256" -Raw).Trim()
$explore = Get-Content -LiteralPath "$linux/explore.json" -Raw | ConvertFrom-Json
$source = $explore.details
if ($linuxHash -cnotmatch '\A[0-9a-f]{64}\z' -or $source.runId -isnot [string] -or
    $source.runId -cnotmatch '\A[0-9a-f]{32}\z' -or $source.effectiveEnvironmentSha256 -isnot [string] -or
    $source.effectiveEnvironmentSha256 -cnotmatch '\A[0-9a-f]{64}\z' -or
    ![object]::Equals($explore.status, 'Passed') -or ![object]::Equals($explore.code, 'GoalSatisfied') -or
    ![object]::Equals($source.postProcessingComplete, $true) -or ![object]::Equals($source.driver, 'codex-ui-explore') -or
    ![object]::Equals($source.preparation.codexVersion, '0.150.1') -or ![object]::Equals($source.recordingState, 'Saved') -or
    ![object]::Equals($source.recordedActions, 1L) -or ![object]::Equals($source.decisions, 1L) -or
    ![object]::Equals($source.actions, 1L)) { throw 'Check Codex Explore' }
if (Get-ChildItem -LiteralPath $runs -Force) { throw 'Use a fresh flight directory' }
$run = Join-Path $runs $source.runId
Copy-Item -LiteralPath "$linux/runs/$($source.runId)" -Destination $run -Recurse -Force
$header = Get-Content -LiteralPath "$run/run.json" -Raw | ConvertFrom-Json
$scenarioHash = (Get-FileHash -LiteralPath "$linux/scenario.json").Hash.ToLowerInvariant()
if (![object]::Equals($header.runId, $source.runId) -or ![object]::Equals($header.identity.buildId, "sha256-$linuxHash") -or
    ![object]::Equals($header.identity.scenarioSha256, $scenarioHash) -or
    ![object]::Equals($header.identity.environmentSha256, $source.effectiveEnvironmentSha256)) { throw 'Check Linux inputs' }
Copy-Item -LiteralPath "$linux/scenario.json" -Destination $scenario
Copy-Item -LiteralPath "$linux/explore.log" -Destination "$root/play.log"
Save-FlightLog explore
& $cli validate --allow-root $root --project "$root/input/playtest.json"
if ($LASTEXITCODE) { throw 'Invalid transferred input' }
& $cli report --allow-root $root --run $run --output "$root/explore.html"
if ($LASTEXITCODE) { throw 'Check transferred Run' }
```

`explore.html` で Goal、後処理、Trace と Recording の保存を確認します。続きは同じ PowerShell で「[候補を作り、AI なしで試す](#候補を作りai-なしで試す)」から行います。試行と正式再生では Windows のビルド ID と実効 Environment が一致し、探索とは異なります。ダッシュボードで探索を探すときは、Linux 側のビルドと実効 Environment を選択します。

### OS と依存物

- [Windows](https://learn.microsoft.com/en-us/dotnet/core/install/windows) では x64 の [Visual C++ 再頒布可能パッケージ v14](https://learn.microsoft.com/en-us/cpp/windows/latest-supported-vc-redist) が必要です。Gua native は `MSVCP140`、`MSVCP140_2`、`VCRUNTIME140`、`VCRUNTIME140_1` を使います。
- Linux は glibc 系の x64 です。[Ubuntu 22.04 の .NET 依存物](https://learn.microsoft.com/en-us/dotnet/core/install/linux-ubuntu-install) は `libc6`、`libgcc-s1`、`libgssapi-krb5-2`、`libicu70`、`libssl3`、`libstdc++6`、`tzdata`、`zlib1g` です。別の OS 版では対応する ICU や OpenSSL の版が変わります。
- [macOS](https://learn.microsoft.com/en-us/dotnet/core/install/macos) では OS の対応状況と Intel x64 / Apple Silicon arm64 の一致を確認します。Tool では dotnet も同じアーキテクチャを使います。
- ランタイムを含む ZIP にも OS ライブラリは必要です。ゲーム実行には別途エンジンと同じプラットフォーム用の Gua を用意します。Codex 本体・資格情報・自動更新は同梱しません。

### ライセンス

Playtest は MIT です。本文は `LICENSE`、同梱物の表示は `notices/`、実際の依存関係は `Gua.Playtest.Cli.deps.json` にあります。NuGet ライブラリを再配布するときは復元した依存物の表示も確認してください。

| パッケージと版 | `notices/` 内のファイル |
| --- | --- |
| Gua.Core、Gua.Runtime、Gua.Testing、Gua.Testing.Recording 1.5.5 と同梱スキーマ・Viewer | `Gua.LICENSE`、`Gua.THIRD-PARTY-NOTICES.txt`、`Viewer.LICENSES.txt` |
| Gua.Execution、Gua.Execution.Cloud、Gua.Execution.Custom、Gua.Execution.Godot 1.0.0 | `GuaQA.LICENSE` |
| Gua.Cloud.Client、Gua.Reporting、Gua.Reporting.Cloud 1.1.0 | `GuaQA.LICENSE` |
| Humanizer.Core 2.14.1 | `Humanizer.LICENSE` |
| Json.More.Net 2.1.1、JsonPointer.Net 5.3.1、JsonSchema.Net 7.3.4 | `JsonEverything.LICENSE` |
| YamlDotNet 18.1.2 | `YamlDotNet.LICENSE` |
| Codex 0.150.1 由来のプロトコルスキーマ | `Codex.LICENSE` |
| ZIP の Microsoft.NETCore.App、Microsoft.AspNetCore.App 10.0 系（正確な版は `Gua.Playtest.Cli.runtimeconfig.json`） | 各 `*.LICENSE.txt`、`*.THIRD-PARTY-NOTICES.txt` |
