# 桌面鼠标（dsh-mouse）

让 agent 操作 Windows 上的真实鼠标指针。**默认锁定**，只有你明确要求「开始用」并批准后才解锁。

## 架构（重要）

DSH 的插件宿主跑在 **Low 完整性**（沙箱基线），它 spawn 出来的任何子进程也是 Low。
Windows 的 UIPI 会**静默丢弃** Low → Medium/High 窗口的鼠标注入（`SendInput` 返回 1，光标不动，`GetLastError=5`）。

所以助手必须跑在沙箱外：

```
DSH 插件（Low）──TCP 127.0.0.1:47841──▶ MouseCoreW.exe（Medium，计划任务拉起）
                                              └─ SendInput → 桌面 / 普通软件
```

- 插件：`@local/dsh-mouse`（本目录），配置 `port: 47841`
- 助手：`<安装目录>\dsh-mouse-helper\MouseCoreW.exe --serve 47841 --token-file <插件 .runtime/token.txt>`
- 启动：计划任务 `dsh-mouse-helper`；启动文件夹里的 `鼠标助手.lnk` 在每次登录时 `schtasks /run` 拉起它

## 工具

| 工具 | 作用 |
|---|---|
| `mouse_status` | 只读：是否上膛、光标坐标、双屏与 DPI、光标下窗口 |
| `mouse_arm` / `mouse_disarm` | 上膛（需批准，默认 5 分钟）/ 立即下膛 |
| `mouse_move` / `mouse_click` | 移动（可缓动）/ 左·右·中键、双击、按住时长 |
| `mouse_drag` | 按住从 A 拖到 B |
| `mouse_scroll` | 滚轮，正数向下 |
| `mouse_hold` / `mouse_release` | 按住 / 松开（游戏、连续操作） |
| `mouse_abort` | 急停：释放所有键并下膛 |
| `mouse_windows` | 只读：光标下窗口、前台窗口的标题 / pid |
| `mouse_screenshot` | 只读：截屏存 PNG，返回路径（再 `read_image` 看图）；可截整屏/单显示器/区域 |

## 安全机制

- **默认锁定**：未上膛时所有会动鼠标的工具直接返回 `not-armed`。
- **人工批准**：`mouse_arm` 走 DSH 审批。
- **自动过期**：默认 5 分钟。
- **急停**：`Ctrl+Alt+F12`（助手端热键，DSH 崩了也能停）。
- **人类接管**：移动/拖拽途中光标偏离预期超过 48px → 松手并报 `human-takeover`。
- **按下前校验**：每次 click 前回读光标，没到目标点就拒绝，**绝不盲点**。
- **审计**：`~/.dsh/mouse/audit-YYYY-MM-DD.jsonl`

## 已知限制

- **DSH 自己以管理员运行**（High），Medium 的助手**点不动 DSH 自己的窗口**；普通软件没问题。
- UAC 弹窗、锁屏属安全桌面，无法自动化。
- 独占全屏 / 反作弊游戏可能忽略注入。
- 坐标是物理像素；混合 DPI 以 `mouse_status.screen.virtual` 为准。

## 助手没起来怎么办

```powershell
# 以普通权限在资源管理器里双击启动文件夹里的「鼠标助手.lnk」，
# 或者手动：
schtasks /run /tn dsh-mouse-helper
```

`schtasks` 从 DSH 沙箱内调用会被拒，必须在资源管理器/普通终端里执行。

## 重新编译

```powershell
csc /nologo /target:winexe /out:helper\MouseCoreW.exe helper\MouseCore.cs   :: 无窗口，给常驻用
csc /nologo /target:exe    /out:helper\MouseCore.exe  helper\MouseCore.cs   :: 控制台版，调试用
```
