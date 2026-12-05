# MeowKdy

妖星乱舞绝境战 P1–P5 可达鸭整合脚本。

作者ID先后无意义，要是使用此脚本，请避免和其它妖星脚本一同启用。

当前版本：`1.0.0.4`。P4石化眼站位与出现时机按XML触发器对齐，两名点名玩家在开始引路时同时取位置，统一分配并锁定左右眼位：H1/H2/D4优先选择较近眼位，优先级相同则比较距离，另一人前往剩余眼位。第一轮立即取位置，第二轮在4秒延迟结束时取位置，之后不随移动重新分配。切换回放主视角时，箭头和圈高亮会切换到当前玩家，并继续使用开始时锁定的目标。每人只显示自己的单条指路，两个眼位都保留落点圈；人群固定指向人群圈中心。

## 下载与使用

- [可达鸭在线脚本库 JSON](https://raw.githubusercontent.com/MewDust/MeowKdy/main/OnlineRepo.json)：将此链接添加到可达鸭的在线脚本库。
- [整合脚本](./MewDust/MeowKdy.cs)：也可下载后作为本地脚本加载，仅启用这一份。

## 来源与整合范围

原作者：Cicero 灵视、Codaaaaaa、Usami、RyougiMio、Errer。

以 Cicero 灵视为基础，同一技能的重复绘制采用灵视实现；补充其他作者的 P1、P3、P4 指路与 P5 绘制和指路。P2 机制方法保持灵视原代码；P4 自动移动相关功能已移除。用户设置按阶段排列，调试相关选项隐藏，默认值采用整合者当前配置。

本仓库按可达鸭官方脚本库格式，将整合脚本与同名项目文件放在 `MewDust/` 作者目录中。脚本 GUID 为 `7683ff42-5a9b-4987-a4f4-7f148597b19b`，适用区域 ID 为 `1363`。

参考：[KodakkuAssist 脚本编写指南](https://github.com/Karlin-Z/KodakkuAssistScriptLibrary/blob/main/script-writing-guide.md)。

当前版本通过本机 KodakkuAssist 1.0.0.8 / Dalamud 引用的编译检查，0 错误；未进行游戏实战验收。
