# NexDesk 路线 B：自动化执行与限额续跑标准流程（SOP）

> 本流程由顶层主脑（Gemini）统筹调度，所有开发、测试与独立复核子代理统一使用 `opencode-go/deepseek-v4.1-flash`（思考深度 `high` 或 `max`）。

## 1. 角色与模型硬约束

- **总控主脑（Gemini）**：负责架构把关、派发工单、审阅交付与复核结论、更新 `STATE.json`、管理限额休眠与自动唤醒、向用户做节点汇报。
- **执行与复核小弟（唯一指定）**：
  - `providerInstanceId`: `opencode`
  - `model`: `opencode-go/deepseek-v4.1-flash`
  - `options`: `{ "variant": "high" }`（核心底层模块/审单可用 `"max"`）
  - 严禁切换 `opencode/*`、`-free` 或其他收费模型。

## 2. 单工作包（WP）标准流水线

每个工作包严格按 5 步闭环推进：

1. **开单前（主脑）**
   - 读取 [STATE.json](STATE.json) 确认当前 WP 与依赖已完成；
   - 更新 `STATE.json` 中对应 WP 状态为 `in_progress` 并记录开始时间；
   - 基于 [TASK-TEMPLATE.md](TASK-TEMPLATE.md) 生成精确、可独立验收的工单，调用 `delegate_task`（异步）派发给 `opencode-go/deepseek-v4.1-flash`。
2. **执行阶段（DeepSeek 执行小弟）**
   - 先读 `docs/route-b/PLAN.md`、`docs/route-b/STATE.json` 及相关源码；
   - 按工单边界落盘代码与测试，不得破坏仓库原有功能；
   - 必须本地实跑 `dotnet build` + `dotnet test`（及工单指定的压测脚本），把真实命令输出与性能数字汇报回来；
   - 禁止自行 `git push` 或修改安装目录，工作成果留在工作区等待复核与提交。
3. **独立复核阶段（DeepSeek 独立审单小弟）**
   - 每个功能 WP 交付后，主脑必须另起一个**全新上下文**的 `delegate_task`（同样用 `opencode-go/deepseek-v4.1-flash`，`variant: "max"`）做独立代码审查 + 实跑回归；
   - 若审出阻断缺陷：直接派返工单修完再复核，直到零阻断通过；小问题主脑可直接补齐。
4. **验收与固化（主脑）**
   - 核对测试全绿、指标达标；
   - 在本地 git 做一次清晰的里程碑 commit（记录在 `STATE.json`）；
   - 更新 `STATE.json` 与 `PROGRESS.md`，向用户简明汇报节点进展，无缝进入下一个 WP。

## 3. 五小时限额自动唤醒与断点续跑机制（关键）

当调用 `opencode-go/deepseek-v4.1-flash` 子代理触发 **5 小时额度限制 / Rate Limit / 429 / Quota Exhausted** 时，主脑**绝不放弃、绝不自动降级换模型**，而是立刻执行以下 4 步自动续跑闭环：

1. **固化断点现场**：
   - 将当前被限额中断的 WP ID、子代理未完成点、错误原文和预计解限时间写入 `docs/route-b/STATE.json` 的 `quotaPause` 字段；
   - 调用辅助脚本 `scripts/route-b-quota-guard.ps1 -Action RecordPause -WorkPackage <WP-ID> -Reason "<原文>" [-ResumeAt "<ISO时间>"]` 计算精确的解限时间（若报错信息带具体重置时间则取重置时间 + 3 分钟缓冲；否则默认当前时间 + **5 小时 5 分钟**）并同步写入状态文件与系统日志。
2. **注册 T3 Code 自动定时唤醒任务**：
   - 调用 `schedule_task` 创建一个一次性定时任务：
     - `schedule`: `{ "type": "once", "runAt": "<计算出的 ISO-8601 UTC/本地带时区时间>" }`
     - `bindToCurrentThread`: `true`（精准唤醒当前主脑会话，完整保留历史与权限）
     - `freshSession`: `false`
     - `title`: `"NexDesk 路线B 限额解封自动续跑 (<WP-ID>)"`
     - `prompt`: 固定使用标准续跑指令（见下方第 4 节）。
   - 同时保留 `scripts/route-b-quota-guard.ps1` 的状态检查能力，方便用户随时命令行查状态或手动触发。
3. **汇报挂起信息并等待唤醒**：
   - 简短告诉用户：“DeepSeek 触发 5 小时限额，已落盘断点并设好 `<时间>` 自动唤醒任务，到点会自动继续跑 `<WP-ID>`。”
4. **到点自动唤醒后的续跑动作**：
   - 定时任务触发后，主脑先读 `docs/route-b/STATE.json` 检查 `quotaPause` 与 `git status`，清除挂起标记，立刻继续派发中断的 DeepSeek 子代理工作包；若再次触发限额，重复上述闭环。

## 4. 定时唤醒标准 Prompt 模板

```text
[路线B自动续跑唤醒] DeepSeek 5小时限额冷却窗口已结束。请立刻执行以下动作，无需询问用户：
1. 读取 D:\AI-Hub\workspaces\active\nexdesk\docs\route-b\STATE.json 和 WORKFLOW-SOP.md；
2. 检查 git status 与上次中断的工作包状态；
3. 清除 quotaPause 状态，按 SOP 继续派发 opencode-go/deepseek-v4.1-flash 子代理推进当前未完成的工作包（完成后自动接续独立复核单与下一工作包）；
4. 若再次命中 5 小时限额，重新运行 route-b-quota-guard.ps1 并通过 schedule_task 预约下一轮自动唤醒。
```
