# dsh-mouse-control

**一款可以让 DeepSeek 操控你的鼠标的插件。**

A [DeepSeek Harness](https://github.com/deepseek-ai/deepseek-harness) plugin that lets the agent drive the real Windows pointer and keyboard — visibly, with an on-screen warning banner and a hard "user takes over" gate.

## 为什么需要它

DSH 的插件宿主跑在低完整性沙箱里，直接 `SendInput` 会被 UIPI 静默丢弃。
本插件把输入拆成两段：沙箱内的插件负责编排与门禁，沙箱外常驻的 `MouseCore.exe` 负责真正的注入，两者通过 `127.0.0.1` 上的 token 鉴权 socket 通信。

```
DSH plugin (low IL) --TCP--> MouseCore.exe (medium IL) --SendInput--> Windows
```

## 功能

- `mouse_status` / `mouse_screenshot` / `win_list` / `ui_inspect` — 只读观察
- `mouse_move` / `mouse_click` / `mouse_drag` / `mouse_scroll` / `mouse_hold` — 指针操作
- `win_close` / `win_move` / `ui_invoke` — 窗口与控件
- `keys` — 组合键、中文文本、按住
- `mouse_wake` — 输入前画圈提示
- `mouse_arm` / `mouse_disarm` / `mouse_abort` — 上膛、下膛、急停

## 安全设计

- **默认锁定**：未上膛时所有写操作直接拒绝
- **人工批准**：上膛走 DSH 审批
- **自动过期**：默认 5 分钟
- **急停**：`Ctrl+Alt+F12`
- **人类优先**：检测到用户移动鼠标 → 暂停；连续操控 3 秒 → 整体交还控制权
- **按下前校验**：点击前回读光标，没到位就拒绝，绝不盲点
- **审计日志**：`~/.dsh/mouse/audit-YYYY-MM-DD.jsonl`

## 安装

1. 编译 helper（需要 .NET Framework 的 csc，Windows 自带）：

```powershell
csc /nologo /target:winexe /out:helper\MouseCoreW.exe /r:System.Drawing.dll /r:System.Windows.Forms.dll helper\MouseCore.cs
```

2. 因为沙箱限制，helper 必须跑在沙箱外（中完整性）。推荐用计划任务拉起：

```powershell
schtasks /create /tn "dsh-mouse-helper" /tr "\"<插件目录>\helper\MouseCoreW.exe\" --serve 47841 --token-file \"<插件目录>\.runtime\token.txt\"" /sc once /st 23:58 /f
schtasks /run /tn "dsh-mouse-helper"
```

3. 在 profile 里安装本插件并启用。

## 已知限制

- 管理员权限窗口（UIPI）、UAC 弹窗、锁屏安全桌面无法操作
- 独占全屏 / 反作弊游戏可能忽略注入
- Chromium/CEF 界面默认不暴露无障碍树，`ui_inspect` 只能读到空壳

## License

MIT
