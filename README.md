# Claude 中文插件（Windows · 3P 模式）

把 Claude 桌面版第三方推理（3P）模式的界面切换为简体中文。插件只在运行时调用 Claude 自带的语言系统，不修改 Claude 的安装文件。

已在 Claude Desktop 20.10192.1（Windows x64）上验证，详见[测试结果](docs/testing.md)。

![切换为中文后的 Claude 界面](docs/screenshot.png)

## 环境要求

- Windows 10 或更高版本（含 Windows Server），带有系统自带的 .NET Framework 4。
- 已安装 Claude 桌面版，并至少以 3P 模式启动过一次。
- 构建和运行都无需管理员权限，也无需额外安装软件。

## 从源码构建

仓库不包含可执行文件，请先在仓库根目录构建：

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

构建脚本使用 Windows 自带的 .NET Framework 4 编译器，输出：

- `dist\ClaudeI18n.exe`：主程序，已内置脚本和词典
- `dist\停用中文插件.cmd`：一键停用脚本
- `dist\LICENSE`：本项目的 MIT 许可证
- `dist\licenses\`：第三方许可证

可用 `-OutDir <dir>` 指定其他输出目录，例如 `powershell -ExecutionPolicy Bypass -File build.ps1 -OutDir out`。

## 使用方法

1. 双击 `dist\ClaudeI18n.exe`。如果 Claude 没有运行，插件会自动启动它。
2. 首次启用时，插件会开启 Claude 自带的开发者模式。如果 Claude 正在运行，按提示点击“重启 Claude”。
3. 等待几秒，界面变为中文。切换期间请不要操作键盘和鼠标。

插件在后台运行，托盘区有一个橙色“中”字图标。之后新打开的 Claude 窗口、刷新页面或重启 Claude，都会自动切换为中文。

插件不会开机自启。重启电脑后需要再次运行 `ClaudeI18n.exe`。

## 停用

任选一种方式：

- 再次双击 `ClaudeI18n.exe`，或左键单击托盘图标，然后点击“停用并还原”。
- 右键单击托盘图标，选择“停用并还原”。
- 双击与 `ClaudeI18n.exe` 同目录的 `停用中文插件.cmd`。

停用后 Claude 恢复原来的语言，开发者模式恢复原状，插件的数据目录 `%LOCALAPPDATA%\ClaudeI18n` 会被删除。之后可以直接删除 `dist` 目录。

## 命令行

在 `dist` 目录中运行（PowerShell 中需加 `.\` 前缀）：

| 命令 | 作用 |
| --- | --- |
| `ClaudeI18n.exe` | 启用；已在运行时打开控制面板 |
| `ClaudeI18n.exe disable` | 停用并还原 |
| `ClaudeI18n.exe status` | 查看状态 |
| `ClaudeI18n.exe reload` | 重新应用中文 |
| `ClaudeI18n.exe discover` | 显示检测到的 Claude 版本和语言模块 |
| `ClaudeI18n.exe help` | 显示用法 |
| 在命令后追加 `--yes` | 自动同意重启 Claude 的询问，如 `ClaudeI18n.exe run --yes` |

## 工作原理

1. 只读扫描 Claude 安装目录中的 `ion-dist.asar`，找到语言状态模块（通常是 `assets/v1/shared-0-*.js`）。
2. 记录原有设置，然后在 Claude 用户数据目录（通常为 `%LOCALAPPDATA%\Claude-3p`）的 `developer_settings.json` 中临时开启 `allowDevTools`。
3. 通过 Claude 自带的开发者工具（Ctrl+Alt+I）在页面内存中运行脚本。词典经文件选择框读入内存。这两个辅助窗口由插件自动操作，随后关闭。
4. 脚本在页面的 `i18n-catalogs` 清单中临时加入 `zh-Hans`，从内存提供中文词典，并调用 Claude 自己的语言切换接口。原生菜单使用 Claude 内置的官方中文。
5. 停用时先显式切回原语言，再清除临时设置。

## 隐私与安全

- 不修改 Claude 安装文件、签名、权限或服务。
- 插件不联网、无遥测，不设置网络代理，不安装证书，不开放调试端口。
- 不读取 API 密钥和聊天内容。翻译完全走 Claude 的语言系统，不改写页面文字，聊天内容保持原样。
- 只修改与语言和开发者模式相关的几个设置项。日志只记录时间、状态码、Claude 版本号和异常类型。
- 启用期间 Claude 菜单中会出现“开发者”菜单。开发者工具能在 Claude 内执行代码，请不要粘贴来源不明的代码。

## 已知限制

- 构建出的 `ClaudeI18n.exe` 没有数字签名，Windows SmartScreen 可能弹出警告。
- 组织策略禁用开发者模式（`developerModeEnabled: false`）时无法使用。
- 每次切换约需 3～6 秒，期间 Claude 窗口会短暂获得焦点，任务栏可能闪现辅助窗口。
- 如果你自己开着 Claude 的开发者工具，插件会跳过切换。关闭后在控制面板中点击“重新应用中文”。
- 在 Claude 的语言菜单里手动选择其他语言后，插件会在该窗口停止切换。
- 词典覆盖 20.10192.1 界面词条的 98.8%。少量词条和 Claude 按功能开关下发的部分文字仍为英文。
- Claude 大版本更新后可能失效，此时界面保持原语言。如果 Claude 已内置简体中文，插件会提示直接在 Claude 设置中切换。
- Claude 的开发者工具会自行保存少量界面偏好和命令历史。历史中只有本插件运行的脚本及其参数（如原语言），不含词典。

## 测试

```powershell
powershell -ExecutionPolicy Bypass -File tests\run-all.ps1
```

C# 测试（`tests\discovery`、`tests\profile`）只需要 Windows。运行时测试（`tests\runtime`）需要 Node.js 18 或更高版本，词典测试（`tests\dictionary`）需要 Python 3.7 或更高版本，缺少对应工具时会跳过该组测试。测试不会启动 Claude，也不会修改用户配置。

手工测试结果见 [docs/testing.md](docs/testing.md)。

## 重新生成词典

仓库已附带 `data\zh-Hans.json`，一般无需重新生成。如需更新，准备以下内容（只需 Python 3 标准库）：

- `--src`：javaht/claude-desktop-zh-cn 的 git 检出目录。
- `--ion`：从 Claude 安装目录 `resources\ion-dist.asar` 解包出的目录，其中的脚本和官方词典用于校验每条译文。

```powershell
python tools/build_dict.py --src path/to/claude-desktop-zh-cn --ion path/to/ion-dist
python tools/validate_dict.py [--ion path/to/ion-dist] [file]
```

`build_dict.py` 的输出是确定的，默认写入 `data\zh-Hans.json` 并更新 `licenses\`。修正和补充的译文在 `tools\dict_overrides.json` 中。常用选项：`--version`（提交上没有版本标签时必填）、`--report <file>`（输出详细报告）、`--min-coverage`（最低覆盖率，默认 98.5%，低于该值时不写入）。

`validate_dict.py` 默认只检查格式和 ICU 语法；加上 `--ion` 后还会检查占位符和覆盖率。校验通过时退出码为 0，发现错误时为 1。

词典更新后需要重新构建。

## 目录结构

| 路径 | 内容 |
| --- | --- |
| `build.ps1` | 构建脚本 |
| `src/` | C# 主程序：定位 Claude 和语言模块、记录与还原设置、加载脚本、托盘界面 |
| `runtime/` | 在 Claude 页面内运行的脚本 |
| `data/` | 简体中文词典 |
| `tools/` | 词典生成与校验工具 |
| `tests/` | 自动化测试 |
| `LICENSE` | 本项目的 MIT 许可证 |
| `licenses/` | 第三方许可证与声明 |
| `scripts/` | 一键停用脚本 |
| `docs/` | 测试结果与截图 |

## 致谢与许可

本项目以 MIT 许可证发布，见 [LICENSE](LICENSE)。

词典基于 [javaht/claude-desktop-zh-cn](https://github.com/javaht/claude-desktop-zh-cn) 1.4.39（MIT 许可，Copyright (c) 2025 javaht）。本项目合并并校验了其中的译文，修正了导航按钮“Forward”等 3 处译法，并补充 240 条。许可证和改动说明见 [licenses/](licenses/)。

## 免责声明

本插件为非官方工具，与 Anthropic 无关，也未获其认可或支持。Claude 是 Anthropic 的商标。使用风险由使用者自行承担。
