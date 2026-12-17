# OpenDesign 余额浮窗

在 Windows 桌面查看当前 OpenDesign 工作区的 **API 钱包余额**和 **Coding Plan 额度**。浮窗可以自由移动、缩放和置顶，也可以在登录 Windows 后自动打开。

**[下载 Windows 便携 ZIP](https://github.com/miletovo/opendesign-balance-widget/releases/latest/download/OpenDesignWidget-Windows.zip)**

## 开始使用

1. **准备 DSH。** 安装 DeepSeek Harness 桌面版和 `dsh-cost-meter` 插件。已验证的组合是 DSH Desktop `0.2.2-rc.1` 与 `dsh-cost-meter` `1.9.118`。可以在 DSH 中安装插件，或在退出 DSH 桌面版后使用其自带的 `dsh` 命令安装。[插件安装说明](https://github.com/Han-1413141/dsh-cost-meter/blob/master/docs/install-troubleshooting.md#desktop-安装与更新)

   ```powershell
   dsh plugin --profile desktop add dsh-cost-meter
   ```

2. **授权 OpenDesign。** 打开 DSH 的 **设置 → 费用 → 额度 → OpenDesign**，勾选卡片并点击 **一键获取额度凭据**。在浏览器中打开的 OpenDesign 官方页面批准设备登录，回到 DSH 刷新。确认卡片已经显示目标工作区的余额。浏览器授权只在首次连接或登录失效时需要。[OpenDesign 授权说明](https://github.com/Han-1413141/dsh-cost-meter/blob/master/docs/opendesign-billing.md#中文)

3. **打开浮窗。** 在 Windows 10 或 11 下载并解压便携 ZIP，双击 **`OpenDesignWidget.exe`**。ZIP 内的 `使用说明.txt` 包含首次配置步骤。日常查看时无需先打开 DSH，保留 DSH 桌面端、插件和已保存的授权即可。

## 浮窗操作

| 操作 | 方法 |
| --- | --- |
| 移动 | 按住卡片空白处或文字拖动 |
| 调整大小 | 拖动右下角斜纹手柄，或右键选择 100%、125%、150% |
| 调整余额字号 | 右键 → 余额字号，选择 34、40（默认）或 46，只调整余额数字 |
| 置顶 | 点击右上角图钉 |
| 刷新 | 点击右上角圆形箭头，或按 F5 |
| 找回浮窗 | 双击 Windows 通知区域的图标 |
| 登录自启 | 右键浮窗或托盘图标，勾选「登录 Windows 时启动」 |
| 退出 | 点击右上角 `×` |

位置、大小、余额字号和置顶状态都会保存。如果上次使用的显示器已经断开，应用会把浮窗移回可见区域。启用自启后，下一次登录当前 Windows 账户时会恢复浮窗。再次取消勾选即可关闭自启。

## 读数和常见问题

- **API 钱包余额**以美元显示。**5 小时 / 7 天已用**显示套餐窗口已用百分比以及重置倒计时，鼠标停在倒计时上可看具体时间。适用窗口取决于工作区套餐。浮窗启动时立即查询，之后每 60 秒自动刷新。手动刷新后从该次查询起重新计时。
- **提示授权失效或权限不足**时，在 DSH 的 OpenDesign 卡片重新授权，确认工作区后回到浮窗刷新。模型推理 API Key 无法用于查账单。
- **刷新失败但还有金额**时，浮窗会标记并保留本次运行中上一次成功的读数。恢复网络后可手动刷新。
- **找不到插件**时，检查 `dsh-cost-meter` 是否装在 DSH **桌面端**的 `desktop` 配置中，然后在 DSH 设置确认 OpenDesign 卡片已经启用。

## 数据和本地文件

浮窗复用已安装插件的查询逻辑，使用已保存的 OpenDesign 授权访问官方账单服务。授权信息留在 DSH 凭据库中。用于显示的钱包和额度读数保留在运行内存，浮窗不会把它们写入项目源码或配置文件。位置、缩放、余额字号和置顶设置保存在 `%LOCALAPPDATA%\OpenDesignBalanceWidget\window.json`。启用自启时，程序也会在该目录保存一份用于登录启动的副本。

## 从源码构建

在 Windows 上下载或克隆仓库，在项目目录打开 PowerShell 执行以下命令。构建使用 .NET Framework C# 编译器，生成文件为 `bin\OpenDesignWidget.exe`。

```powershell
powershell.exe -NoProfile -File .\build-widget.ps1
```

### 自定义左上角图标

仓库附带默认图标。可在本机构建时传入自己的 PNG 或 JPEG，使它只用于浮窗左上角。

```powershell
powershell.exe -NoProfile -File .\build-widget.ps1 -HeaderIcon .\my-icon.png
```
