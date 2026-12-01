# Roulette Tracker

Windows 10/11 欧式轮盘结果追踪器。自动模式只截取用户框选的屏幕区域，使用本地 Tesseract OCR 识别开奖号码，并在连续 8 帧读到相同号码后自动记录，不要求逐次确认。

## 功能

- 屏幕区域框选（推荐只框开奖菱形中的号码）
- 本地 OCR 自动读取欧式号码 0–36；首次启动时下载英文 OCR 模型
- 连续帧稳定检测与重复结果锁定，识别提示消失后等待下一转
- 手动添加、双击最近结果纠正、撤销最近记录
- SQLite 本地保存、最近结果统计、CSV 导出

## 要求

- Windows 10 或 11
- .NET 8 SDK（或 Visual Studio 2022 的 .NET 桌面开发工作负载）
- 首次启动需要网络以下载 OCR 模型

## 运行

```powershell
cd "D:\Github\lindong-main"
dotnet restore
 dotnet run --project .\RouletteTracker.csproj
```

启动后点击“选择号码区域”，在游戏画面上拖动框住开奖标牌中央的数字，再点击“开始自动记录”。如果游戏画面不是主显示器，请先将它移动到主显示器。识别数据和配置保存在 `%LOCALAPPDATA%\RouletteTracker`。

> OCR 可能误识别，建议运行时观察预览并使用双击纠正/撤销。历史结果是描述性统计，不能可靠预测下一转。本程序不下注、不自动操作游戏。
