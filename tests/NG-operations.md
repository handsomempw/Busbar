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
| MES_UPLOADED | INTEGER | CHECK 过程行上传 MES 幂等标记（上一批修复） |
| DCW_STABLE_MAX_CURRENT | REAL | DCW 保压满 2 秒最大采样电流原始值，不换算；非 DCW/无有效保压采样/超时/通信异常/历史行 NULL |
| TV_CURRENT_HIGH_LIMIT | REAL | 本行模式 MES 设定电流上限（mA，取 targetValue）；未下发/跨工单/IR/点检/双Y/历史行 NULL |
| TV_CURRENT_LOW_LIMIT | REAL | 本行模式 MES 设定电流下限（mA，取独立参数 targetValue）；NULL 语义同上 |

DCW_STABLE_MAX_VOLTAGE 及 RetestEntryCounter 已在基线中存在。模板与建库 SQL 已含本批三列（29 物理列），旧工单库首次打开由 EnsureSchemaColumns 自动补列，历史行新列 NULL。IX_Busbar_SN_ID 是新增本地索引。首次打开大工单库会创建索引，发布前用与现场同规模的副本测首次打开耗时和空间。上传 .db 整文件时保留一致性快照，确认备份能正常打开。跨库按列抽取时核对字段白名单，尤其检查 SELECT * 和按列序号复制。

Oracle 旧写入方法（SaveBusBarData、SaveNullableBusBarData、BuildAoiProcessInsertSql）保持原有 19 列显式 INSERT 不变；标准线 CHECK1 电测行改走 SaveStandardBusBarData 写 22 列，三新列由本地行快照读回上传，其余行仍为 NULL。TVINFO 保留中文显示，综合结论进 RESULT，报工失败说明走 errorDesc。上线顺序：**先**由 MES/DBA 执行 [云端加列脚本](../database-migrations/oracle_current_and_limits.sql)（只 ADD 3 个 NUMBER NULL 可空列，不改名不删列），**再**整包替换程序；在 Navicat 中执行 [Oracle 只读预检](../database-migrations/oracle_ng_preflight.sql) 核对 22 列可见性、DATA_TYPE=NUMBER、NULLABLE=Y 与连接实例。DDL 前预检时三新列显示 MISSING 属预期，DDL 后应 22 列全 FOUND；MISSING 也可能是元数据权限问题。

若服务器需要独立统计结构化不良，优先设计 RISK_LEVEL 与 FAILURE_CODE 两列，并同时调整电测、AOI、离线补传和客户端绑定。仅加列会得到空值。当前项目未提供外部同步程序和线上表结构，外部任务仍需独立确认。报文联调时特别验证自定义名称长度、单引号及分隔符。

### 交付模板与升级

[default.db](../database-migrations/default.db) 是按项目读写字段生成的空白 SQLite 模板。[建库 SQL](../database-migrations/sqlite_default.sql) 供复查或在空库重建。主工程构建时仅在输出目录缺少 数据库/default.db 时复制。现场更新前备份原模板并对照自定义列及触发器，替换模板只影响以后新建的工单。旧工单由首次打开时的补列逻辑维护，保留现场数据。模板应包含空的 BusbarCompressionData 和 RetestEntryCounter，且 PRAGMA integrity_check 返回 ok。

## 已执行的业务口径

| 标准工位场景 | 机器人回包 | 归档及动作 |
|---|---|---|
| 前检缺图、超时或触发异常 | NG1 | 有效身份写 TAKEPHOTO1=0，D1003=1。耐压、IR 跳测，免计数。CHECK1 报 PRE_PHOTO_NG，跳过电测过程上传 |
| 电测或 AOI 入口核验异常 | NG1 | CHECK_FAILED，保留已有电测，跳过 AOI，计数事务回滚，CHECK1 报工 |
| 电测高风险、历史锁定或电测次数用尽 | NG2 | 耐压入口/CHECK1 按 RETEST_LIMIT 分流；**扫码阶段另有只读历史 NG2 拦截**：身份/工单/混批/次数预检通过后、写 D800 与建账前查本工单库历史 NG2，命中回 D1001=2、弹窗取走产品、记一行日志，不写 D800、不建账、不计数、不上传 MES、不报工（不落 RETEST_LIMIT）；无库或查询异常放行且日志分开 |
| 电测低风险或本轮未测 | NG3 | 具体项目依工艺规则判定，本轮未测保留空项目码；Start() 入口连接失败/仪器实例为空记 `TV_NO_PRESSURE_CONNECT_FAIL`（未加压可复测，不登记已测待落库） |
| AOI 入口次数用尽 | NG4 | CHECK1 返回 AOI_RETEST_LIMIT，保存电测实测结果及 AOI 超限原因，跳过拍摄。超限不增加次数 |
| AOI 实测不良 | NG4 | CHECK2 记录 AOI_NG，保留点位；AOI 工具内部状态独立 |
| 综合通过 | OK | 归档风险列为空 |

- 产品身份无效时前检继续写 2。点检和双 Y 采用独立入口。PLC 旧表中的 D1003 说明以现场有效身份下的完成握手约定为准。
- 同站同设备 10 秒内仅复用最新未分类且无耐压文本的占位行。前检只写拍照字段，保留已判行。普通产品电测与 AOI 独立计数，只有 NG2 形成全局复测拦截。AOI 超限在 CHECK1 已经与机器人交互，直接回 NG4；后续同 SN 的 AOI 次数仍受上限约束。
- 工单库在同一事务内检查 NG2 和累计次数。参数下发或启动前回读失败按 NG3 处理。耐压入口异常、参数失败及拦截确认记录后写 1；无法确认分流证据时写 2，人工核对实物与报工。CHECK1 已取得结论后即使归档失败也按已知结论报工并记录日志。缺失工单库时保留现场，禁止用空模板替换。

- **NG3 实际触发窗口（验收口径）**：标准线 PLC 顺序流先执行 `DownloadTvParametersWithRetry` 再 `Start()`，故仪器未上电/断网/参数失败先落 `PARAM_DOWNLOAD_FAIL`（或 `PARAM_READBACK_FAIL`）NG3；`TV_NO_PRESSURE_CONNECT_FAIL`（NG3）覆盖**参数下发与回读成功后、Start() 入口 TCP 连接失败**（200 ms 重连失败）或启动前实例被置空的窄窗口，不覆盖仪器未上电的整段过程；`meter==null` 在标准主流的实际可达性需验证。启动指令发送失败及启动后一切异常仍保守 NG2。
- **映射 D8**。新判定优先采用有效 XML 等级，PASS 保持合格；同一项目已有归档等级则按归档复判。SHORT/GFI、BREAKDOWN、UPPER/HI-LIMIT、ARC、OV 采用 NG2，LOWER/LO-LIMIT、ERROR、RISELOW 采用 NG3。已配置为结束码的 ABORT 按测试中止 NG3。未识别的报文按通信异常策略处理。标准线普通件新增诊断分类：已进入过程采样且持续有响应测满时长未收束 → `[ACW/DCW]测试超时未完成` 对应 `TV_ACW_TIMEOUT`/`TV_DCW_TIMEOUT`（NG2）；已加压后测中持续无响应/断线（连续 Fetch 失败达阈值）及从未成功 Fetch、结束态矛盾、未知状态连续 3 次 → `COMM_FAIL`（NG2）；Start() 入口连接失败/仪器实例为空（未发 START、未加压）→ `TV_NO_PRESSURE_CONNECT_FAIL`（NG3）。`测试超时未完成` 与 `未加压可复测-仪器连接失败` 是上位机诊断标记，不写入 `耐压状态映射.xml`；点检、双Y 不启用新分类。自定义仪器码可配置 Display、FailureCode 和 RiskLevel。等级缺失或非法时先按内置原码，再按已知业务项目，仍无法判断则 NG2 并告警。保留历史中文唯一匹配，重名记录无原码时按未知处理。修改 XML 后重启并核对有效配置。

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
3. 先由 DBA 执行 [oracle_current_and_limits.sql](../database-migrations/oracle_current_and_limits.sql) 并用 `oracle_ng_preflight.sql` 验收 22 列全 FOUND，再整包替换主程序、AT9620.dll、SQLITEDATABASE.dll、**MES_ORACLE_DATABASE.dll** 与已核对的 XML（严禁只换主 EXE，否则 CHECK1 调用 `SaveStandardBusBarData` 会 MissingMethodException 导致已报工但机器人收不到回包）。留存旧版本、工单库及模板，回退时保留云端新增可空列。回退前验证旧程序能识别隔离依据，必要时人工拦截待核验产品。
