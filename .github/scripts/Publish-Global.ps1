$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$manifest = Get-Content -LiteralPath 'manifest/AutomaticHunting.json' -Raw | ConvertFrom-Json
$tag = 'v' + $manifest.AssemblyVersion
$displayVersion = $manifest.AssemblyVersion -replace '^(\d+\.\d+)\.0\.0$', '$1'
$repository = 'WayneXXDD/AutomaticHuntingGlobal'
$notesPath = Join-Path $env:RUNNER_TEMP 'automatic-hunting-release.md'
@'
繁體中文介面的國際服狩獵跟車插件。

2.5.1.0 新增 MappingTheRealm 2.0 尋路。自動模式優先使用 MTR，也可指定使用 MTR 或 vnavmesh。支援跟車、手動標點、車頭改點、跨圖抵達後重新尋路與 A 怪落地、S 怪懸停。

2.5.0.3 修正車頭改點被忽略的問題。同圖 60 秒內只過濾距離不足 5m 的重複標點，忽略訊息不再延長計時。附近改點從目前位置重新尋路，保留 A 怪戰鬥保護，跨圖分開判斷。

2.5.0.2 新增插件總開關：小浮窗（含精簡模式）與設定視窗標題列均顯示「啟動插件／關閉插件」。每次載入與登出後先關閉，其他設定保留。關閉時停止跟車、清除待執行的標點，取消延遲切線與導航；再次啟動不會恢復舊工作。完成首次設定後也不會直接開始跟車。關閉時一併取消尚未完成的招募操作；清空設定也使用相同停止流程。

2.4.5.10 在設定視窗右上角新增摺疊箭頭。點一下收成標題列，再點一下恢復原本的視窗大小與分頁。

2.4.5.9 修正隊伍傳送時舊尋路延遲完成的情況。舊工作結束後會清除最後的路點，並由落地位置重新出發。恢復到標點時會查詢地面高度，恢復到已知怪物落點時則使用原本的高度。同圖過圖訊號遺漏時，也會檢查一秒內至少 80 公尺的位置跳動。

2.4.5.8：修正導航途中接受隊伍傳送後沿用舊路線的問題。偵測過圖後停止舊導航，等待舊尋路結束並清除舊路點；角色、地圖與導航就緒後，直接從目前位置重新尋路到保留的目的地，不會再自動傳送一次。若目的地位於另一張地圖則等待，新的標點與停止操作可取代或取消恢復。自動跟車與手動前往標點均適用。

2.4.5.7：新增「A 怪搜尋半徑」，預設 200 公尺，可調整 50～500 公尺。接近標點時依設定半徑提早搜尋，找不到會繼續靠近到 10 公尺內，最多再搜尋 5 秒。仍只辨識遊戲已載入的附近怪物，不會繞圈搜尋。保持每 0.5 秒檢查一次，S 怪辨識半徑維持原值。

2.4.5.6：跟車設定新增「自動傳送」，預設開啟。關閉後同張地圖仍自動飛向車頭標點；不同地圖保留最新標點，等待隊伍或手動傳送抵達後再導航。此時略過自動切線與其水晶傳送重試，手動跨服與傳送工具仍可使用。

2.4.5.5：修正國際服車頭的完整姓名被空白拆開，導致已收到喊話仍不跟隨的問題。喊話辨識與車頭位置查找皆依勾選清單比對完整姓名，並停止大量寫入空白發話者的除錯紀錄。

- 設定介面、狀態訊息、提示與說明統一為繁體中文。
- 加入地圖、怪物和坐騎名稱的繁體中文顯示譯文；遊戲辨識與儲存的原始名稱保持不變。
- 隨插件附上 Noto 繁體中文字型，並檢查全部內建文字所需的字元。
- 保留原作者 SFY 署名，以及 MappingTheRealm 2.0、vnavmesh 導航與 Lifestream 跨服／分流功能。

此版本以測試版提供；已通過編譯、自動檢查與字型涵蓋檢查，仍需遊戲內實測。
'@ | Set-Content -LiteralPath $notesPath -Encoding utf8
$existingText = gh release view $tag --repo $repository --json assets 2>$null
if ($LASTEXITCODE -eq 0) {
    $existing = $existingText | ConvertFrom-Json
    $asset = @($existing.assets | Where-Object { $_.name -ceq 'AutomaticHunting.zip' })
    if ($asset.Count -ne 1) { throw 'Existing release has an incomplete package.' }
    $expected = 'sha256:' + (Get-FileHash -LiteralPath dist/AutomaticHunting.zip -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($asset[0].digest -cne $expected) { throw 'This version already exists with different content. Increase the version; do not overwrite it.' }
} else {
    gh release create $tag 'dist/AutomaticHunting.zip' 'dist/build-info.json' --repo $repository --target $env:GITHUB_SHA --title "AutomaticHunting Global $displayVersion" --notes-file $notesPath
    if ($LASTEXITCODE -ne 0) { throw 'Unable to publish the verified Global package.' }
}
# Verify the public download before advertising it in the plugin manifest.
$publishedArchive = Join-Path $env:RUNNER_TEMP ('automatic-hunting-download-' + [Guid]::NewGuid().ToString('N') + '.zip')
Invoke-WebRequest -Uri $manifest.DownloadLinkInstall -OutFile $publishedArchive -MaximumRetryCount 3 -RetryIntervalSec 5
$publishedHash = (Get-FileHash -LiteralPath $publishedArchive -Algorithm SHA256).Hash.ToLowerInvariant()
$builtHash = (Get-FileHash -LiteralPath dist/AutomaticHunting.zip -Algorithm SHA256).Hash.ToLowerInvariant()
if ($publishedHash -cne $builtHash) { throw 'The public download differs from the tested package.' }
Write-Output "Verified public release download SHA256 $publishedHash"
Copy-Item -LiteralPath manifest/AutomaticHunting.json -Destination AutomaticHunting.json
git config user.name 'github-actions[bot]'
git config user.email '41898282+github-actions[bot]@users.noreply.github.com'
git add -- AutomaticHunting.json
git diff --cached --quiet
if ($LASTEXITCODE -eq 0) { exit 0 }
if ($LASTEXITCODE -ne 1) { throw 'Unable to inspect the distribution manifest.' }
git commit -m 'Publish verified Global plugin download manifest'
if ($LASTEXITCODE -ne 0) { throw 'Unable to commit the distribution manifest.' }
git push origin HEAD:main
if ($LASTEXITCODE -ne 0) { throw 'Unable to publish the distribution manifest.' }
