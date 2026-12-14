# DPPM 界面 UI 改版方案

结合当前桌面端实机界面与目标示意图，本方案用于在 `NAND-workbench` 中落地 **DPPM 计算页面**的 UI 改版，重点细化了逐区域差异、**「合格 / 超标」图标与状态展示规范**，以及 WPF 层的具体改动点。

---

## 一、总体原则与外壳边界

* **保留应用主壳不变**：左侧导航栏（`总览 / NAND 计时 / Bake 取样 / 待办 / DPPM 计算 / 设置`）、左下角 `深色主题` 切换与底部状态栏（`冷白主题` 等）全部保持原样，不破坏工作台整体一致性。
* **页面顶栏保持极简**：保留当前左侧文档图标 + `DPPM 计算` 标题，**不加**面包屑、`v2.5` 版本徽标及右上角 `导出报表 / 系统设置 / 用户` 按钮；设置继续走左侧 `设置` 导航，顶栏右侧仅留一个空占位容器（`DppmHeaderRightSlot`）供后续扩展。
* **兼容双主题与零逻辑侵入**：所有新增色值统一以 `DynamicResource` 注册到 `Controls.xaml`（同时提供冷白与深色主题色值），不改动 `DppmCore.ps1` 与 `DppmWorkbook.ps1` 的核心计算及导出逻辑。

---

## 二、逐区域改版对比（桌面端现状 → 改版目标）

| 区域 | 当前桌面端现状 | 改版目标与调整要点 |
| :--- | :--- | :--- |
| **顶部参数配置卡** | 无分区标题；单行平铺；输入 `60` 时 `60%` 按钮无高亮反馈；`目标 DPPM` 无单位后缀；`填入示例` 位于下方左卡右上角 | 增加标题 `目标与置信度配置`；`目标 DPPM` 输入框内置右侧浅灰单位 `PPM`；`60% / 90% / 95% / 99%` 快捷按钮与输入框双向联动并补齐**蓝底白字高亮态**（建议仅保留数字框 + 快捷按钮，去掉滑块以防误拖且节省横向宽度）；将 `填入示例` 移至本卡最右侧，语义上与整页参数填入对齐 |
| **左卡：单批次抽样检验** | 标题 `单批次计算`；标签在输入框左侧；`添加到批次` 在右上角；4 个独立灰框；`不良率/DPPM` 小数位过长（如 `0.0937207123%`）；`达标判定` 为纯黑文字 | 标题改为 `单批次抽样检验`；输入区改为**上标签两列等宽**（`检验总数 (N)`、`不良数 (d)`）+ 下方说明文字；数值统一千分位与合理小数位（完整精度放 Tooltip）；结果区合并为**一体化浅灰/偏白指标条**（垂直细线分隔），`单侧上限` 附带置信度说明（如 `(60% 置信度)`），`判定` 列使用**图标 + 文本**状态展示；将蓝底 `+ 添加到批次` 按钮移至**卡片右下角**，与指标条底边齐平 |
| **右卡：零不良抽样评估** | 标题 `零不良抽样`；说明文字在上、3 个等权灰框在下；`建议抽样量` 未突出；缺少零不良风险提示条 | 标题改为 `零不良抽样评估`（右侧对齐放置蓝色 `ⓘ 请填写抽样目标`，填完目标后自动隐藏）；**指标条上移至说明上方**，容器底色**更偏白**（`#FCFDFE` + 浅灰细边框）；指标顺序调整为 **`建议抽样数 (n)` 居左**，采用**大号加粗蓝色**（`20px~22px`，`#1D4ED8`）突出核心结果，右侧 `目标 DPPM` 与 `判定基准` 采用**较小号黑色字**（`14px`，`#0F172A`）；下方放置浅蓝提示条 `须观察到 0 件不良；零不良不等于零风险。` 与泊松模型说明 |
| **下部：批次管理卡** | 缺少保存文件路径状态行；缺少快捷键编辑提示；表格仅在空态展示居中文字；底部汇总栏仅一行 `累计汇总：—` | 标题栏 `批次管理` + `共 N 批次` 胶囊，右侧保留 `加载批次记录` 与蓝底 `保存批次记录`；第二行补回**文件路径状态行**（文件夹图标 + `尚未选定保存文件（未指定本地 .xlsx 存储路径）` + `选择文件` 按钮）；第三行左侧放 `全表置信水平 (%)` + `双击或按 F2 编辑；派生列只读。`，右侧放红框 `删除选中`；表格采用极简横向分隔线、数值列右对齐且等宽数字、`点估计判定` 使用**语义胶囊徽标**、`操作` 列提供行内 `编辑` / `删除`；紧贴表格底部展示**结构化汇总条**（总批次数、总检验数、总不良数、平均不良率、平均 DPPM、达标率） |
| **底部导出说明** | 卡片外侧灰字小提示 | 移入或紧贴批次管理卡底部，以轻量信息提示条展示 `保存为 .xlsx 静态值，不含公式；在 Excel 改动输入后，重新加载即可重算。` |

---

## 三、重点专项：「合格 / 超标」图标与状态展示规范

两处判定区承担不同的视觉任务，**不混用同一种外壳样式**，而是共享同一套语义图标与颜色体系。

### 1. 两处展示形态区分

* **位置 A：单批次抽样检验 KPI 指标条内的「判定」列（无背景框，纯图标 + 文本）**
  * 因为外层已经处于一体化指标条内，此处**不加彩色胶囊底色**，保持与左侧 `不良率 / DPPM / 单侧上限` 同一视觉平面。
  * **结构**：`15×15` 实心矢量图标 + `6px` 间距 + `14px SemiBold` 文字，垂直居中对齐。
  * **状态呈现**：
    * **合格 / 达标**（单侧上限 ≤ 目标 DPPM）：实心绿色圆底白勾图标 + 深色加粗文字 `合格`（或保留业务文案 `已达标`）。
    * **无法证明达标（警示态）**（点估计 ≤ 目标，但单侧上限 > 目标）：实心琥珀黄圆角三角白感叹号图标 + 文字 `无法证明达标`（若横向宽度紧张可简称 `未证明达标`，Tooltip 显示完整解释）。
    * **超标（失败态）**（点估计 DPPM > 目标 DPPM）：实心红色三角白感叹号图标 + 文字 `超标`。
    * **未填写 / 无目标**：隐藏图标，仅显示浅灰破折号 `—`。

* **位置 B：批次管理表格中的「点估计判定」列（胶囊徽标 = 浅底 + 小图标 + 同色系文字）**
  * 表格多行纵向扫视时，需要色块帮助眼睛快速筛出异常批次，因此采用圆角胶囊（`CornerRadius="11"`，`Padding="9,3"`），居中显示。
  * **结构**：胶囊背景 + `12×12` 实心矢量图标 + `4px` 间距 + `12px SemiBold` 同色系文字。
  * **状态呈现**：
    * **合格**：浅绿胶囊底 + 实心绿圆白勾图标 + 深绿文字 `合格`。
    * **超标**：浅琥珀黄（或浅红）胶囊底 + 实心黄/红三角白感叹号图标 + 深琥珀/深红文字 `超标`。
    * **无目标 / 未判定**：浅灰胶囊底 + 灰字 `—`。

### 2. 明暗双主题语义色值表

| 状态 | 元素 | 冷白主题（Light） | 深色主题（Dark） |
| :--- | :--- | :--- | :--- |
| **合格 (`Pass`)** | 图标底色 / 内部符号 | `#22C55E` / `#FFFFFF` | `#22C55E` / `#0B1220` |
| | 胶囊背景 / 胶囊文字 | `#DCFCE7` / `#15803D` | `#1F22C55E` / `#4ADE80` |
| **警示 (`Warn` / 无法证明达标)** | 图标底色 / 内部符号 | `#F59E0B` / `#FFFFFF` | `#F59E0B` / `#0B1220` |
| | 胶囊背景 / 胶囊文字 | `#FEF3C7` / `#B45309` | `#24F59E0B` / `#FBBF24` |
| **超标 (`Fail`)** | 图标底色 / 内部符号 | `#EF4444` / `#FFFFFF` | `#EF4444` / `#FFFFFF` |
| | 胶囊背景 / 胶囊文字 | `#FEE2E2` / `#B91C1C` | `#26EF4444` / `#F87171` |
| **空态 (`None`)** | 胶囊背景 / 文字 | `#F1F5F9` / `#64748B` | `#262B36` / `#94A3B8` |

### 3. WPF 矢量图标实现（严禁使用 Emoji）

Windows 下 WPF 渲染 Emoji（如 `✅`、`⚠️`）容易出现模糊、基线偏移和深色模式白边，统一使用纯矢量 `Path` + `DataTrigger` 控制显隐：

```xml
<!-- 1. 单批次指标条内的「判定」图标+文字（无胶囊底，对应单批次卡片右下区） -->
<StackPanel x:Name="DppmVerdictPanel" Orientation="Horizontal" VerticalAlignment="Center" Margin="0,4,0,0">
    <!-- 合格：实心绿圆 + 白勾 -->
    <Grid x:Name="DppmVerdictPassIcon" Width="15" Height="15" Margin="0,0,6,0" Visibility="Collapsed">
        <Ellipse Fill="{DynamicResource DppmPassIconBrush}"/>
        <Path Data="M 4.2,7.8 L 6.7,10.3 L 11.2,5.0"
              Stroke="White" StrokeThickness="1.7"
              StrokeStartLineCap="Round" StrokeEndLineCap="Round" StrokeLineJoin="Round"/>
    </Grid>

    <!-- 警示 / 超标：实心圆角三角 + 白感叹号（Fail 时将 Fill 切为 DppmFailIconBrush） -->
    <Grid x:Name="DppmVerdictWarnIcon" Width="15" Height="15" Margin="0,0,6,0" Visibility="Collapsed">
        <Path Data="M 7.5,1.2 L 14.0,13.2 Q 14.3,13.8 13.6,13.8 L 1.4,13.8 Q 0.7,13.8 1.0,13.2 Z"
              Fill="{DynamicResource DppmWarnIconBrush}"/>
        <Path Data="M 7.5,5.2 L 7.5,9.2" Stroke="White" StrokeThickness="1.6" StrokeStartLineCap="Round" StrokeEndLineCap="Round"/>
        <Ellipse Width="1.8" Height="1.8" Fill="White" HorizontalAlignment="Center" VerticalAlignment="Bottom" Margin="0,0,0,2.2"/>
    </Grid>

    <TextBlock x:Name="DppmVerdictText"
               Text="—"
               FontSize="14"
               FontWeight="SemiBold"
               Foreground="{DynamicResource TextPrimaryBrush}"
               VerticalAlignment="Center"/>
</StackPanel>
```

```xml
<!-- 2. 批次管理 DataGrid「点估计判定」列单元格模板（胶囊徽标） -->
<DataGridTemplateColumn Header="点估计判定" Width="105">
    <DataGridTemplateColumn.CellTemplate>
        <DataTemplate>
            <Border CornerRadius="11" Padding="9,3" HorizontalAlignment="Center" VerticalAlignment="Center">
                <Border.Style>
                    <Style TargetType="Border">
                        <Setter Property="Background" Value="{DynamicResource DppmNeutralPillBg}"/>
                        <Style.Triggers>
                            <DataTrigger Binding="{Binding VerdictState}" Value="Pass">
                                <Setter Property="Background" Value="{DynamicResource DppmPassPillBg}"/>
                            </DataTrigger>
                            <DataTrigger Binding="{Binding VerdictState}" Value="Warn">
                                <Setter Property="Background" Value="{DynamicResource DppmWarnPillBg}"/>
                            </DataTrigger>
                            <DataTrigger Binding="{Binding VerdictState}" Value="Fail">
                                <Setter Property="Background" Value="{DynamicResource DppmFailPillBg}"/>
                            </DataTrigger>
                        </Style.Triggers>
                    </Style>
                </Border.Style>

                <StackPanel Orientation="Horizontal" VerticalAlignment="Center">
                    <!-- 合格小图标 -->
                    <Grid Width="12" Height="12" Margin="0,0,4,0">
                        <Grid.Style>
                            <Style TargetType="Grid">
                                <Setter Property="Visibility" Value="Collapsed"/>
                                <Style.Triggers>
                                    <DataTrigger Binding="{Binding VerdictState}" Value="Pass">
                                        <Setter Property="Visibility" Value="Visible"/>
                                    </DataTrigger>
                                </Style.Triggers>
                            </Style>
                        </Grid.Style>
                        <Ellipse Fill="{DynamicResource DppmPassIconBrush}"/>
                        <Path Data="M 3.2,6.2 L 5.3,8.3 L 9.0,4.0" Stroke="White" StrokeThickness="1.5"
                              StrokeStartLineCap="Round" StrokeEndLineCap="Round" StrokeLineJoin="Round"/>
                    </Grid>

                    <!-- 超标/警示小图标 -->
                    <Grid Width="12" Height="12" Margin="0,0,4,0">
                        <Grid.Style>
                            <Style TargetType="Grid">
                                <Setter Property="Visibility" Value="Collapsed"/>
                                <Style.Triggers>
                                    <DataTrigger Binding="{Binding VerdictState}" Value="Warn">
                                        <Setter Property="Visibility" Value="Visible"/>
                                    </DataTrigger>
                                    <DataTrigger Binding="{Binding VerdictState}" Value="Fail">
                                        <Setter Property="Visibility" Value="Visible"/>
                                    </DataTrigger>
                                </Style.Triggers>
                            </Style>
                        </Grid.Style>
                        <Path Data="M 6,1 L 11.2,10.6 Q 11.4,11 10.9,11 L 1.1,11 Q 0.6,11 0.8,10.6 Z">
                            <Path.Style>
                                <Style TargetType="Path">
                                    <Setter Property="Fill" Value="{DynamicResource DppmWarnIconBrush}"/>
                                    <Style.Triggers>
                                        <DataTrigger Binding="{Binding VerdictState}" Value="Fail">
                                            <Setter Property="Fill" Value="{DynamicResource DppmFailIconBrush}"/>
                                        </DataTrigger>
                                    </Style.Triggers>
                                </Style>
                            </Path.Style>
                        </Path>
                        <Path Data="M 6,4.2 L 6,7.3" Stroke="White" StrokeThickness="1.4" StrokeStartLineCap="Round" StrokeEndLineCap="Round"/>
                        <Ellipse Width="1.5" Height="1.5" Fill="White" HorizontalAlignment="Center" VerticalAlignment="Bottom" Margin="0,0,0,1.7"/>
                    </Grid>

                    <TextBlock Text="{Binding VerdictText}" FontSize="12" FontWeight="SemiBold" VerticalAlignment="Center">
                        <TextBlock.Style>
                            <Style TargetType="TextBlock">
                                <Setter Property="Foreground" Value="{DynamicResource DppmNeutralPillText}"/>
                                <Style.Triggers>
                                    <DataTrigger Binding="{Binding VerdictState}" Value="Pass">
                                        <Setter Property="Foreground" Value="{DynamicResource DppmPassPillText}"/>
                                    </DataTrigger>
                                    <DataTrigger Binding="{Binding VerdictState}" Value="Warn">
                                        <Setter Property="Foreground" Value="{DynamicResource DppmWarnPillText}"/>
                                    </DataTrigger>
                                    <DataTrigger Binding="{Binding VerdictState}" Value="Fail">
                                        <Setter Property="Foreground" Value="{DynamicResource DppmFailPillText}"/>
                                    </DataTrigger>
                                </Style.Triggers>
                            </Style>
                        </TextBlock.Style>
                    </TextBlock>
                </StackPanel>
            </Border>
        </DataTemplate>
    </DataGridTemplateColumn.CellTemplate>
</DataGridTemplateColumn>
```

---

## 四、关键视觉细节规格

* **右卡指标框底色与字号层级**：
  * 指标框背景采用极浅偏白底色 `#FCFDFE`（深色模式 `#1C222D`），边框 `1px #E5E7EB`，竖向分割线 `1px #E2E8F0`。
  * 左侧 `建议抽样数 (n)`：数值字号 `20px~22px SemiBold`，颜色 `#1D4ED8`（与右上角 `请填写抽样目标` 同色系），带 `≥` 前缀与千分位（如 `≥ 18,326 件`）。
  * 中间 `目标 DPPM` 与右侧 `判定基准`：数值字号 `14px~15px SemiBold`，颜色 `#0F172A`（深色模式 `#E2E8F0`），标题标签统一 `11px~12px #64748B`，避免抢夺左侧主指标的视觉重心。
* **数字排版**：所有 KPI 与表格数字均启用 `Typography.NumeralAlignment="Tabular"`（仓库已内置 `HarmonyOS_Sans_SC_Regular / Medium` 字体），避免输入变化时数字抖动；不良率保留 4 位小数（如 `0.0020%`），DPPM 保留 2 位小数（如 `20.00`），单侧上限保留 1~2 位小数，原始高精度值放入 `ToolTip`。
* **左右双卡齐平**：单批次卡片与零不良卡片放入同一个 `Grid` 的 `Column 0` / `Column 2`，两张卡片内部均采用 `Row 0 (标题 Auto) + Row 1 (主体 *) + Row 2 (底部区域 Auto)` 结构，保证窗口拉伸时底部边界始终对齐。

---

## 五、代码仓改动清单与验收检查

1. **`app/wpf/Controls.xaml`**
   * 新增明暗双主题语义画刷（卡片底、偏白 KPI 条底、信息提示条底、`Pass/Warn/Fail/Neutral` 图标与胶囊色值）。
   * 新增/微调 `DppmCardStyle`、`DppmKpiStripStyle`、`DppmPresetChipStyle`（支持 `Tag="Active"` 蓝底高亮）及现代无竖线 `DataGrid` 样式。
2. **`app/wpf/PageDppm.xaml`**
   * 尽量复用原有 `x:Name`（如输入框、按钮、表格名），减少脚本与测试断链；仅新增 `DppmHeaderRightSlot`、`DppmVerdictPassIcon`、`DppmVerdictWarnIcon`、`DppmZeroPromptText` 等少量展示节点。
   * 调整 `填入示例` 至参数配置卡右侧、调整 `+ 添加到批次` 至左卡右下角、重排右卡上下顺序与三列顺序、补回文件路径状态行与结构化汇总条。
3. **`app/WorkbenchWpf.ps1`**
   * 补齐置信度输入框与 `60/90/95/99` 按钮 `Tag="Active"` 双向同步。
   * 在单批次重算函数与表格行对象中写入 `VerdictState`（`Pass` / `Warn` / `Fail` / `None`），驱动图标切换与胶囊着色。
   * 完善行内 `编辑`（进入行编辑态）与 `删除` 按钮事件，以及表格底部分段式汇总文本拼接。
4. **自动化回归测试**
   * 运行 `tests/wpf/dppm-ui-test.ps1`：核对移动按钮后的控件索引、示例填入、添加/删除批次与判定显示。
   * 运行 `tests/wpf/theme-test.ps1`：分别在 `冷白主题` 与 `深色主题` 下检查图标、胶囊、偏白 KPI 框与浅蓝提示条的对比度，确保无撞色。