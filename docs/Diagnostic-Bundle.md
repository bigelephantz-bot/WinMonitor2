# De-identified diagnostic bundles

WinMonitor can export a small ZIP from **Settings → Diagnostics → Export support bundle**.
The bundle is designed for customer support and engineering triage without requiring the user
to locate or manually edit application files.

## Contents

| Entry | Purpose |
|---|---|
| `README.txt` | Explains the bundle scope and privacy boundary. |
| `summary.json` | WinMonitor/runtime versions, a non-identifying settings summary, polling health and sensor capability counts grouped by category and quantity. |
| `recent-diagnostics.log` | The rolled and active `winmonitor.log` generations, reduced line by line as described below: start, stop, sleep and hardware events, battery health, capacity and cycle count, error text, and the CPU speed, load and power recorded with a suspected power-supply limit. Its times are local; `summary.json` uses UTC. |

Sensor capabilities report only detected and currently reporting counts, such as CPU ×
Temperature or Storage × Level. Sensor IDs, sensor names and hardware names are never written to
the ZIP; while the bundle is being created, these values are held only as an in-memory denylist
for removing them from diagnostic messages.

## Privacy boundary

The default bundle deliberately excludes:

- raw `config.json`, `crash.log`, background CSV logs and session-history samples;
- sensor IDs/names, hardware names, profile names, user labels and all other sensor readings;
- the sensor, reading and foreground application behind each thermal event;
- window positions, custom sound paths and other free-form setting values.

### Log lines are withheld unless reviewed

`winmonitor.log` is written for the person who owns the machine. A `[thermal]` line, for example,
names the application that was in the foreground. The exporter therefore shares the text of a line
only when its category is listed in `DiagnosticBundleExporter.ShareableLogCategories`. Every other
line keeps its time and category, thermal lines also keep the kind of event (`Alert`,
`ThrottleStarted`, `ThrottleEnded`, `PowerLimitStarted`, `PowerLimitEnded`), and lines that do not
look like exactly one log record are withheld.

**When you add a log category, or put new data into an existing one, decide whether it may leave
the machine before you add it to that list.** A category that is not listed stays private.

### Redaction of shared text

From the lines that are shared, and from the last polling failure, WinMonitor removes
Windows/UNC/file-URI paths, the current user/domain/machine names, email addresses, IPv4/MAC
addresses, GUIDs, labeled serial-number or service-tag values, and anything shaped like a sensor ID.
It also removes every current profile name and user label (two or more characters) and every current
sensor and hardware name. Names shorter than four characters (`CPU`) and sensor names of one plain
English word (`Voltage`) stay, because they are generic. All rules are matched against the original
text and overlapping matches are merged, so removing one identifier cannot leave part of another
behind. A long log is shortened only after redaction and only between lines. The ZIP uses fixed
entry names, so source paths are not stored as archive metadata.

Redaction is intentionally conservative and can remove part of an error line after a path. It is
still best-effort because operating-system and third-party exception messages can contain
arbitrary text. Review the three small text files before sharing when an organization has stricter
data-handling requirements.

The exporter writes a temporary ZIP beside the selected destination and atomically replaces the
destination only after the archive closes successfully. An interrupted export therefore does not
leave a completed-looking partial support bundle.

---

# 去識別化診斷包

WinMonitor 可從 **設定 → 診斷 → 匯出診斷包** 產生小型 ZIP，讓客服或工程人員取得必要資訊，
而不必請使用者尋找或手動編輯程式檔案。

診斷包只包含版本與安全的設定摘要、依「類別 × 物理量」彙總的感測器偵測數量、輪詢健康狀態、
失敗原因，以及經處理的近期 `winmonitor.log`（啟動、結束、睡眠與硬體事件、電池健康度、容量與循環次數、錯誤訊息，
以及疑似供電不足時記下的 CPU 速度、負載與功耗；時間為本機時間，`summary.json` 則使用 UTC）。它不包含
原始 `config.json`、`crash.log`、CSV 歷史、其他感測器讀值、感測器 ID／名稱、硬體名稱、設定檔名稱、
使用者標籤、視窗位置或音效路徑。

**記錄內容預設不分享。** `winmonitor.log` 是寫給機器擁有者看的，例如 `[thermal]` 會記下當時的前景程式。
因此只有列在 `DiagnosticBundleExporter.ShareableLogCategories` 的類別會保留文字；其他類別只保留時間與
類別名稱，熱事件另外保留事件種類，不像記錄格式的行則不輸出內容。新增記錄類別，或在既有類別加入新資料時，
請先判斷是否適合離開這台機器，再決定要不要加入清單。

保留的文字在寫入前會遮罩 Windows／UNC／file URI 路徑、目前使用者／網域／機器名稱、電子郵件、
IPv4／MAC 位址、GUID、有標籤的序號或 service tag，以及符合感測器 ID 格式的文字；另外遮罩目前所有的
設定檔名稱與使用者標籤（兩個字元以上），以及感測器與硬體名稱；少於四個字元的名稱（如 `CPU`）與單一英文單字的感測器名稱（如 `Voltage`）屬於通用名稱，會保留。
由於作業系統或第三方例外訊息仍可能包含任意文字，若組織有更嚴格的資料處理規範，分享前仍應檢查 ZIP 內的
三個小型文字檔。
