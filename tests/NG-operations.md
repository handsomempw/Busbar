# NG 工位决策记录与上线核对

适用于标准压合产线。接口按业务名称定位，行号随代码演进。工艺规则变更时同步更新依据、决策状态、边界用例及现场回执。标准产品采用 OK、NG1、NG2、NG3、NG4 五种机器人回包。

## 数据库与上传

本地工单库在 SQLITEDATABASE/LOCAL.cs 的 CheckDataBase → EnsureSchemaColumns 自动补列。相对 31725b3，BusbarCompressionData 增加以下可空列。历史行保留 NULL。

| 列 | 类型 | 业务用途 |
|---|---|---|
| TV_TERMINAL_CODE | TEXT | ACW/DCW 最终采信的原码，矛盾或测前失败为空 |
| FAILURE_CODE | TEXT | 主不良代码。合格、未测试可为空 |
| FAILURE_NAME | TEXT | 主不良代码的业务名称，供诊断与追溯 |
| RISK_LEVEL | TEXT | NG1 前检或核验异常、NG2 隔离、NG3 可复测、NG4 视觉；合格留空。复测仍受次数限制 |
| RETEST_SEQ | INTEGER | 预留列，当前计数查询 RetestEntryCounter |

DCW_STABLE_MAX_VOLTAGE 及 RetestEntryCounter 已在基线中存在。IX_Busbar_SN_ID 是新增本地索引。首次打开大工单库会创建索引，发布前用与现场同规模的副本测首次打开耗时和空间。上传 .db 整文件时保留一致性快照，确认备份能正常打开。跨库按列抽取时核对字段白名单，尤其检查 SELECT * 和按列序号复制。

Oracle 的 SaveBusBarData 与 BuildAoiProcessInsertSql 均显式写原有 19 列。TVINFO 保留中文显示，综合结论进 RESULT，报工失败说明走 errorDesc。当前五列仅在本地保存。在 Navicat 中分别执行 [Oracle 只读预检](../database-migrations/oracle_ng_preflight.sql) 的查询，核对连接的实例、19 列可见性、RESULT 和 TVINFO 的字符或字节容量，以及最长配置文案。MISSING 也可能是元数据权限问题。既有直流电压列另有历史迁移脚本，执行前确认环境和权限。

若服务器需要独立统计结构化不良，优先设计 RISK_LEVEL 与 FAILURE_CODE 两列，并同时调整电测、AOI、离线补传和客户端绑定。仅加列会得到空值。当前项目未提供外部同步程序和线上表结构，外部任务仍需独立确认。报文联调时特别验证自定义名称长度、单引号及分隔符。

### 交付模板与升级

[default.db](../database-migrations/default.db) 是按项目读写字段生成的空白 SQLite 模板。[建库 SQL](../database-migrations/sqlite_default.sql) 供复查或在空库重建。主工程构建时仅在输出目录缺少 数据库/default.db 时复制。现场更新前备份原模板并对照自定义列及触发器，替换模板只影响以后新建的工单。旧工单由首次打开时的补列逻辑维护，保留现场数据。模板应包含空的 BusbarCompressionData 和 RetestEntryCounter，且 PRAGMA integrity_check 返回 ok。

## 已执行的业务口径

| 标准工位场景 | 机器人回包 | 归档及动作 |
|---|---|---|
| 前检缺图、超时或触发异常 | NG1 | 有效身份写 TAKEPHOTO1=0，D1003=1。耐压、IR 跳测，免计数。CHECK1 报 PRE_PHOTO_NG，跳过电测过程上传 |
| 电测或 AOI 入口核验异常 | NG1 | CHECK_FAILED，保留已有电测，跳过 AOI，计数事务回滚，CHECK1 报工 |
| 电测高风险、历史锁定或电测次数用尽 | NG2 | 同机同工单按 SN 查询历史 NG2，超限或锁定以 RETEST_LIMIT 分流 |
| 电测低风险或本轮未测 | NG3 | 具体项目依工艺规则判定，本轮未测保留空项目码 |
| AOI 入口次数用尽 | NG4 | CHECK1 返回 AOI_RETEST_LIMIT，保存电测实测结果及 AOI 超限原因，跳过拍摄。超限不增加次数 |
| AOI 实测不良 | NG4 | CHECK2 记录 AOI_NG，保留点位；AOI 工具内部状态独立 |
| 综合通过 | OK | 归档风险列为空 |

- 产品身份无效时前检继续写 2。点检和双 Y 采用独立入口。PLC 旧表中的 D1003 说明以现场有效身份下的完成握手约定为准。
- 同站同设备 10 秒内仅复用最新未分类且无耐压文本的占位行。前检只写拍照字段，保留已判行。普通产品电测与 AOI 独立计数，只有 NG2 形成全局复测拦截。AOI 超限在 CHECK1 已经与机器人交互，直接回 NG4；后续同 SN 的 AOI 次数仍受上限约束。
- 工单库在同一事务内检查 NG2 和累计次数。参数下发或启动前回读失败按 NG3 处理。耐压入口异常、参数失败及拦截确认记录后写 1；无法确认分流证据时写 2，人工核对实物与报工。CHECK1 已取得结论后即使归档失败也按已知结论报工并记录日志。缺失工单库时保留现场，禁止用空模板替换。

- **映射 D8**。新判定优先采用有效 XML 等级，PASS 保持合格；同一项目已有归档等级则按归档复判。SHORT/GFI、BREAKDOWN、UPPER/HI-LIMIT、ARC、OV 采用 NG2，LOWER/LO-LIMIT、ERROR、RISELOW 采用 NG3。已配置为结束码的 ABORT 按测试中止 NG3。未识别的报文按通信异常策略处理。自定义仪器码可配置 Display、FailureCode 和 RiskLevel。等级缺失或非法时先按内置原码，再按已知业务项目，仍无法判断则 NG2 并告警。保留历史中文唯一匹配，重名记录无原码时按未知处理。修改 XML 后重启并核对有效配置。

## D3 兼容修补与重构 TODO

当原校验返回不良且分类器没有明确主因，ReconcileCheck 沿用原分流并补齐本地原因，保留专门的未测与通信异常分支。以普通件前检通过、阻值 1、上限 50、单模式 ACW、仪器 PASS 为例：

| 输入 | 原 Check1 | 补齐后的结果 |
|---|---|---|
| 2700 V、压力通过 | 0 | OK，风险列 NULL |
| 0 V、压力通过 | 2 | NG2，TV_CHECK，耐压测试不合格 |
| 2700 V、压力为空 | 3 | NG3，CHECK_DATA，阻值或压力数据异常 |

**TODO** 后续按工单、SN、轮次 ID 一次读取完整快照。先校验是否允许进入工位，再按模式核实电测证据与字段完整性。统一产生机器人回包、报工条件、中文主因和归档字段。以旧、新两套只读判定并行回放，复核缺行、双测首项失败、IR 尾行、重发 CHECK、点检及 AOI-only。确认结果一致后再替换旧整数码分支。验收应核对零重复计数、零漏回包、消息次序与真实 PLC 节拍。

## 发布前核验

1. 先按 [测试手册](README.md) 离线回放。核验现场 XML、机器人五值协议、前检超时握手、工位异常写 2、双测顺序与工单切换。对比实际库规模下首次建索引及锁等待与 PLC 超时阈值。
2. 复测风险按实际数据估计。统计同工单同站同 SN 的相邻扫码间隔与前一轮判定，核对 10 秒内重扫、重复前检、数据库锁错误和归档失败。已去重事件要结合扫码日志，单看表行会漏计。短时重扫触发条件已实证，现场发生率取决于日志样本。
3. 配套发布主程序、AT9620.dll、SQLITEDATABASE.dll 与已核对的 XML。留存旧版本、工单库及模板。回退前验证旧程序能识别隔离依据，必要时人工拦截待核验产品。
