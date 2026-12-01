# Roulette Tracker

Windows 10/11 欧式轮盘本地追踪器原型。

## 功能

- 欧式号码 0–36 手动添加
- SQLite 本地数据保存
- 实时红/黑/绿、总转数统计
- 最热门号码展示
- CSV 导出
- 可手动修正识别流程（识别前确认）

## 要求

- Windows 10 或 11
- .NET 8 SDK
- Visual Studio 2022（.NET 桌面开发工作负载）

## 运行

```powershell
cd "D:\Github\Roulette tracker"
dotnet restore
dotnet run
``>

> 历史结果可用于统计展示，但不能可靠预测下一转。应用不会代为下注。
