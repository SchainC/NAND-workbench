# DPPM 界面 UI 优化方案

对照目标视觉稿与当前 WPF 界面，核心优化不在于重画控件，而在于**重构信息层级、统一卡片底部指标条基线、补全语义化状态徽标**，同时保持顶栏极简。

---

## 一、区域改造对照（现状 → 目标）

| 界面区域 | 当前状态 | 改造目标与定制调整 |
| :--- | :--- | :--- |
| **顶部标题栏** | 左侧图标 + `DPPM 计算`，无多余元素 | **保留极简顶栏**：去掉面包屑、`v2.5` 徽标及右侧全部按钮（不放导出报表、系统设置图标、用户图标）。设置继续复用现有 `PageSettings.xaml` 主导航；顶栏右侧仅保留一个空的占位容器（如 `x:Name="DppmHeaderRightSlot"`），供后续接入账号功能时直接挂载，不破坏当前视觉留白。 |
| **顶部参数卡** | 单行平铺，无分区标题，`99%` 按钮未高亮，`填入示例` 在下方卡片 | 增加卡片标题 `目标与置信度配置`；`目标 DPPM` 输入框内置右侧单位后缀 `PPM`；**保留 `60% / 90% / 95% / 99%` 快捷按钮（不改回滑块）**并补齐选中高亮态；将 `填入示例` 按钮移至本卡最右侧，语义上与整页参数填入对齐。 |
| **左卡：单批次抽样检验** | 左标签行内排列；`添加到批次` 在右上角；4 个独立灰底结果块，判定为纯黑文字 | 标题改为 `单批次抽样检验`；输入区改为**上标签 + 两列等宽布局**（`检验总数 (N)`、`不良数 (d)`）+ 下方提示语；结果区改为**一体化浅灰指标条**（垂直细线分隔），判定改用带图标的语义色徽标；将蓝底 `+ 添加到批次` 按钮移至**卡片右下角**，与指标条同行右对齐。 |
| **右卡：零不良抽样评估** | 顶部一行灰字 + 3 个独立灰框 + 底部小字 | 标题改为 `零不良抽样评估`；加入浅蓝信息提示条（`须观察到 0 件不良；零不良不等于零风险。`）；空目标时展示醒目蓝色引导提示；底部采用与左卡**完全同高的浅灰指标条**（`目标 DPPM` \| `建议抽样数 (n)` \| `判定基准`），实现左右双卡底部视觉齐平。 |
| **下部：批次记录卡** | 缺少保存路径提示行；空表仅有居中文字；汇总栏仅一行 `累计汇总：—` | 标题栏右侧放 `加载批次记录` 与主蓝按钮 `保存批次记录`；第二行补回文件路径状态行（`尚未选定保存文件...` + `选择文件` 按钮）；第三行左侧放 `全表置信水平 (%)` + 快捷编辑提示，右侧放红框 `删除选中`；表格升级为仅横向分隔线、数值右对齐、`合格/超标` 胶囊徽标 + 行内 `编辑/删除` 操作；表格底部紧贴结构化汇总条。 |

---

## 二、代码仓改动范围与职责拆分

基于当前仓库结构，改动集中在 4 个文件，无需改动 `DppmCore.ps1` 和 `DppmWorkbook.ps1` 的计算与导出核心：

* **`app/wpf/Controls.xaml`**：补充/微调可复用的视觉 Token 与样式（卡片容器、一体化指标条、状态胶囊徽标、置信度快捷 Chip 选中态、内置单位后缀输入框、现代 `DataGrid` 行与表头模板）。**注意使用 `DynamicResource` 定义颜色画刷**，避免硬编码色值导致现有主题切换测试 `tests/wpf/theme-test.ps1` 失效。
* **`app/wpf/PageDppm.xaml`**：按上述 4 个卡片区域重排 XAML 网格与间距，**尽量保留原有控件的 `x:Name`**，减少事件绑定与自动化测试的改动成本。
* **`app/WorkbenchWpf.ps1`**：补充 4 处轻交互逻辑——置信度输入框与 `60/90/95/99` 按钮高亮态双向联动、单批次与表格判定结果写入语义状态标记（供样式触发绿/黄/红色）、结构化累计汇总指标拼接、行内 `编辑` / `删除` 按钮响应。
* **`tests/wpf/dppm-ui-test.ps1`**：若调整了 `填入示例`、`添加到批次` 或文件路径按钮的名称/层级，同步更新 UI 断言并回归验证。

---

## 三、核心 WPF 实现方案

### 1. 视觉规范与复用样式（`app/wpf/Controls.xaml`）

仓库已内置 `HarmonyOS_Sans_SC_Regular.ttf` 与 `HarmonyOS_Sans_SC_Medium.ttf`，数字列开启 `Typography.NumeralAlignment="Tabular"` 即可消除数字跳动与错位。在 `Controls.xaml` 中补充语义画刷与组件样式（暗色主题字典同步给出对应深色值）：

```xml
<!-- 亮色主题语义 Token（暗色主题字典需声明同名 Key） -->
<SolidColorBrush x:Key="DppmPageBgBrush" Color="#F5F7FA"/>
<SolidColorBrush x:Key="DppmCardBgBrush" Color="#FFFFFF"/>
<SolidColorBrush x:Key="DppmCardBorderBrush" Color="#E2E8F0"/>
<SolidColorBrush x:Key="DppmSubSurfaceBrush" Color="#F8FAFC"/>
<SolidColorBrush x:Key="DppmDividerBrush" Color="#E2E8F0"/>
<SolidColorBrush x:Key="DppmInfoBgBrush" Color="#EFF6FF"/>
<SolidColorBrush x:Key="DppmInfoBorderBrush" Color="#BFDBFE"/>
<SolidColorBrush x:Key="DppmInfoTextBrush" Color="#1D4ED8"/>
<SolidColorBrush x:Key="DppmSuccessBgBrush" Color="#DCFCE7"/>
<SolidColorBrush x:Key="DppmSuccessTextBrush" Color="#15803D"/>
<SolidColorBrush x:Key="DppmWarnBgBrush" Color="#FEF3C7"/>
<SolidColorBrush x:Key="DppmWarnTextBrush" Color="#B45309"/>
<SolidColorBrush x:Key="DppmDangerBorderBrush" Color="#FCA5A5"/>
<SolidColorBrush x:Key="DppmDangerTextBrush" Color="#DC2626"/>

<!-- 统一圆角卡片容器 -->
<Style x:Key="DppmCardStyle" TargetType="Border">
    <Setter Property="Background" Value="{DynamicResource DppmCardBgBrush}"/>
    <Setter Property="BorderBrush" Value="{DynamicResource DppmCardBorderBrush}"/>
    <Setter Property="BorderThickness" Value="1"/>
    <Setter Property="CornerRadius" Value="10"/>
    <Setter Property="Padding" Value="20,16"/>
    <Setter Property="Effect">
        <Setter.Value>
            <DropShadowEffect Color="#0F172A" BlurRadius="12" ShadowDepth="2" Opacity="0.04"/>
        </Setter.Value>
    </Setter>
</Style>

<!-- 底部一体化浅灰 KPI 指标条 -->
<Style x:Key="DppmKpiStripStyle" TargetType="Border">
    <Setter Property="Background" Value="{DynamicResource DppmSubSurfaceBrush}"/>
    <Setter Property="BorderBrush" Value="{DynamicResource DppmCardBorderBrush}"/>
    <Setter Property="BorderThickness" Value="1"/>
    <Setter Property="CornerRadius" Value="8"/>
    <Setter Property="Padding" Value="14,10"/>
</Style>

<!-- 置信度快捷 Chip 按钮（用 Tag="Active" 切换选中高亮） -->
<Style x:Key="DppmPresetChipStyle" TargetType="Button">
    <Setter Property="Height" Value="32"/>
    <Setter Property="MinWidth" Value="48"/>
    <Setter Property="Padding" Value="10,0"/>
    <Setter Property="Margin" Value="6,0,0,0"/>
    <Setter Property="Background" Value="{DynamicResource DppmCardBgBrush}"/>
    <Setter Property="BorderBrush" Value="{DynamicResource DppmCardBorderBrush}"/>
    <Setter Property="BorderThickness" Value="1"/>
    <Setter Property="Foreground" Value="#334155"/>
    <Setter Property="Cursor" Value="Hand"/>
    <Setter Property="Template">
        <Setter.Value>
            <ControlTemplate TargetType="Button">
                <Border x:Name="Bd"
                        Background="{TemplateBinding Background}"
                        BorderBrush="{TemplateBinding BorderBrush}"
                        BorderThickness="{TemplateBinding BorderThickness}"
                        CornerRadius="6"
                        Padding="{TemplateBinding Padding}">
                    <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
                </Border>
                <ControlTemplate.Triggers>
                    <Trigger Property="IsMouseOver" Value="True">
                        <Setter TargetName="Bd" Property="Background" Value="#F1F5F9"/>
                    </Trigger>
                    <Trigger Property="Tag" Value="Active">
                        <Setter TargetName="Bd" Property="Background" Value="{DynamicResource DppmInfoBgBrush}"/>
                        <Setter TargetName="Bd" Property="BorderBrush" Value="#2563EB"/>
                        <Setter Property="Foreground" Value="#1D4ED8"/>
                        <Setter Property="FontWeight" Value="SemiBold"/>
                    </Trigger>
                </ControlTemplate.Triggers>
            </ControlTemplate>
        </Setter.Value>
    </Setter>
</Style>

<!-- 表格/判定区语义胶囊徽标（Tag: Pass / Fail / Warn） -->
<Style x:Key="DppmStatusPillStyle" TargetType="Border">
    <Setter Property="CornerRadius" Value="11"/>
    <Setter Property="Padding" Value="10,3"/>
    <Setter Property="HorizontalAlignment" Value="Center"/>
    <Setter Property="Background" Value="#F1F5F9"/>
    <Style.Triggers>
        <Trigger Property="Tag" Value="Pass">
            <Setter Property="Background" Value="{DynamicResource DppmSuccessBgBrush}"/>
        </Trigger>
        <Trigger Property="Tag" Value="Fail">
            <Setter Property="Background" Value="{DynamicResource DppmWarnBgBrush}"/>
        </Trigger>
    </Style.Triggers>
</Style>
```

### 2. 页面核心骨架（`app/wpf/PageDppm.xaml`）

重点展示顶栏留白占位、参数卡内置 `PPM` 后缀、以及**中部左右双卡底线对齐 + 右下角 `+ 添加到批次`** 的精确 `Grid` 结构：

```xml
<Grid Background="{DynamicResource DppmPageBgBrush}">
    <Grid.RowDefinitions>
        <RowDefinition Height="Auto"/> <!-- 极简顶栏 -->
        <RowDefinition Height="Auto"/> <!-- 目标与置信度配置 -->
        <RowDefinition Height="Auto"/> <!-- 中部双栏卡片 -->
        <RowDefinition Height="*"/>    <!-- 下部批次记录 -->
        <RowDefinition Height="Auto"/> <!-- 底部静态值提示 -->
    </Grid.RowDefinitions>

    <!-- 1. 极简顶栏：去掉面包屑、v2.5、右侧按钮，仅保留标题与未来账号占位容器 -->
    <Grid Grid.Row="0" Margin="0,0,0,16">
        <Grid.ColumnDefinitions>
            <ColumnDefinition Width="Auto"/>
            <ColumnDefinition Width="*"/>
            <ColumnDefinition Width="Auto"/>
        </Grid.ColumnDefinitions>
        <StackPanel Grid.Column="0" Orientation="Horizontal" VerticalAlignment="Center">
            <Border Width="32" Height="32" CornerRadius="8" Background="{DynamicResource DppmInfoBgBrush}" Margin="0,0,10,0">
                <!-- 沿用现有页面文档图标 -->
            </Border>
            <TextBlock Text="DPPM 计算" FontSize="20" FontWeight="SemiBold" VerticalAlignment="Center"/>
        </StackPanel>
        <!-- 视觉占位容器：当前隐藏/无内容，后续接入账号体系时直接挂入 -->
        <StackPanel x:Name="DppmHeaderRightSlot" Grid.Column="2" Orientation="Horizontal" VerticalAlignment="Center"/>
    </Grid>

    <!-- 2. 目标与置信度配置卡片 -->
    <Border Grid.Row="1" Style="{StaticResource DppmCardStyle}" Margin="0,0,0,14">
        <StackPanel>
            <TextBlock Text="目标与置信度配置" FontSize="14" FontWeight="SemiBold" Margin="0,0,0,12"/>
            <Grid>
                <Grid.ColumnDefinitions>
                    <ColumnDefinition Width="Auto"/>
                    <ColumnDefinition Width="*"/>
                    <ColumnDefinition Width="Auto"/>
                </Grid.ColumnDefinitions>

                <StackPanel Grid.Column="0" Orientation="Horizontal" VerticalAlignment="Center">
                    <TextBlock Text="目标 DPPM" VerticalAlignment="Center" Margin="0,0,8,0"/>
                    <!-- 输入框 + 内置 PPM 后缀 -->
                    <Border BorderBrush="{DynamicResource DppmCardBorderBrush}" BorderThickness="1" CornerRadius="6" Height="34" Padding="10,0">
                        <Grid>
                            <Grid.ColumnDefinitions>
                                <ColumnDefinition Width="90"/>
                                <ColumnDefinition Width="Auto"/>
                            </Grid.ColumnDefinitions>
                            <TextBox x:Name="DppmTargetBox" BorderThickness="0" Background="Transparent" VerticalContentAlignment="Center"/>
                            <TextBlock Grid.Column="1" Text="PPM" Foreground="#94A3B8" FontSize="12" VerticalAlignment="Center" Margin="6,0,0,0"/>
                        </Grid>
                    </Border>

                    <TextBlock Text="置信水平 (%)" VerticalAlignment="Center" Margin="20,0,8,0"/>
                    <TextBox x:Name="DppmConfidenceBox" Width="64" Height="34" VerticalContentAlignment="Center"/>

                    <!-- 保留快捷置信度按钮 -->
                    <Button x:Name="DppmConf60Btn" Content="60%" Style="{StaticResource DppmPresetChipStyle}"/>
                    <Button x:Name="DppmConf90Btn" Content="90%" Style="{StaticResource DppmPresetChipStyle}"/>
                    <Button x:Name="DppmConf95Btn" Content="95%" Style="{StaticResource DppmPresetChipStyle}"/>
                    <Button x:Name="DppmConf99Btn" Content="99%" Style="{StaticResource DppmPresetChipStyle}"/>

                    <TextBlock Text="60% 沿用模板预设，并非质量标准建议。"
                               Foreground="#64748B" FontSize="12" VerticalAlignment="Center" Margin="14,0,0,0"/>
                </StackPanel>

                <!-- 填入示例移至参数卡最右侧 -->
                <Button x:Name="DppmSampleBtn" Grid.Column="2" Content="填入示例" Height="34" Padding="14,0"/>
            </Grid>
        </StackPanel>
    </Border>

    <!-- 3. 中部双栏卡片（通过 Shared Grid Row 保证左右高度及底部 KPI 严格齐平） -->
    <Grid Grid.Row="2" Margin="0,0,0,14">
        <Grid.ColumnDefinitions>
            <ColumnDefinition Width="*"/>
            <ColumnDefinition Width="14"/>
            <ColumnDefinition Width="*"/>
        </Grid.ColumnDefinitions>

        <!-- 左卡：单批次抽样检验 -->
        <Border Grid.Column="0" Style="{StaticResource DppmCardStyle}">
            <Grid>
                <Grid.RowDefinitions>
                    <RowDefinition Height="Auto"/>
                    <RowDefinition Height="*"/>
                    <RowDefinition Height="Auto"/>
                </Grid.RowDefinitions>

                <TextBlock Grid.Row="0" Text="单批次抽样检验" FontSize="14" FontWeight="SemiBold" Margin="0,0,0,14"/>

                <!-- 上标签两列输入区 -->
                <StackPanel Grid.Row="1" Margin="0,0,0,16">
                    <Grid>
                        <Grid.ColumnDefinitions>
                            <ColumnDefinition Width="*"/>
                            <ColumnDefinition Width="14"/>
                            <ColumnDefinition Width="*"/>
                        </Grid.ColumnDefinitions>
                        <StackPanel Grid.Column="0">
                            <TextBlock Text="检验总数 (N)" FontSize="12" Foreground="#475569" Margin="0,0,0,6"/>
                            <TextBox x:Name="DppmTotalBox" Height="36" VerticalContentAlignment="Center"/>
                        </StackPanel>
                        <StackPanel Grid.Column="2">
                            <TextBlock Text="不良数 (d)" FontSize="12" Foreground="#475569" Margin="0,0,0,6"/>
                            <TextBox x:Name="DppmDefectBox" Height="36" VerticalContentAlignment="Center"/>
                        </StackPanel>
                    </Grid>
                    <TextBlock Text="填写检验总数和不良件数。" FontSize="12" Foreground="#64748B" Margin="0,8,0,0"/>
                </StackPanel>

                <!-- 底部：左侧一体化 KPI 条 + 右下角主按钮 “+ 添加到批次” -->
                <Grid Grid.Row="2">
                    <Grid.ColumnDefinitions>
                        <ColumnDefinition Width="*"/>
                        <ColumnDefinition Width="12"/>
                        <ColumnDefinition Width="Auto"/>
                    </Grid.ColumnDefinitions>

                    <Border Grid.Column="0" Style="{StaticResource DppmKpiStripStyle}">
                        <Grid>
                            <Grid.ColumnDefinitions>
                                <ColumnDefinition Width="*"/>
                                <ColumnDefinition Width="Auto"/>
                                <ColumnDefinition Width="*"/>
                                <ColumnDefinition Width="Auto"/>
                                <ColumnDefinition Width="1.3*"/>
                                <ColumnDefinition Width="Auto"/>
                                <ColumnDefinition Width="1.1*"/>
                            </Grid.ColumnDefinitions>
                            <StackPanel Grid.Column="0">
                                <TextBlock Text="不良率" FontSize="11" Foreground="#64748B"/>
                                <TextBlock x:Name="DppmRateText" FontSize="14" FontWeight="SemiBold" Typography.NumeralAlignment="Tabular" Margin="0,3,0,0"/>
                            </StackPanel>
                            <Rectangle Grid.Column="1" Width="1" Fill="{DynamicResource DppmDividerBrush}" Margin="10,2"/>
                            <StackPanel Grid.Column="2">
                                <TextBlock Text="DPPM" FontSize="11" Foreground="#64748B"/>
                                <TextBlock x:Name="DppmValueText" FontSize="14" FontWeight="SemiBold" Typography.NumeralAlignment="Tabular" Margin="0,3,0,0"/>
                            </StackPanel>
                            <Rectangle Grid.Column="3" Width="1" Fill="{DynamicResource DppmDividerBrush}" Margin="10,2"/>
                            <StackPanel Grid.Column="4">
                                <TextBlock Text="单侧上限" FontSize="11" Foreground="#64748B"/>
                                <TextBlock x:Name="DppmUpperText" FontSize="14" FontWeight="SemiBold" Typography.NumeralAlignment="Tabular" Margin="0,3,0,0"/>
                            </StackPanel>
                            <Rectangle Grid.Column="5" Width="1" Fill="{DynamicResource DppmDividerBrush}" Margin="10,2"/>
                            <StackPanel Grid.Column="6">
                                <TextBlock Text="判定" FontSize="11" Foreground="#64748B"/>
                                <TextBlock x:Name="DppmVerdictText" FontSize="14" FontWeight="SemiBold" Margin="0,3,0,0"/>
                            </StackPanel>
                        </Grid>
                    </Border>

                    <!-- 主行动按钮位于右下角 -->
                    <Button x:Name="DppmAddBatchBtn"
                            Grid.Column="2"
                            Content="+ 添加到批次"
                            VerticalAlignment="Bottom"
                            Height="38"
                            Padding="16,0"
                            Background="#2563EB"
                            Foreground="White"
                            FontWeight="SemiBold"/>
                </Grid>
            </Grid>
        </Border>

        <!-- 右卡：零不良抽样评估 -->
        <Border Grid.Column="2" Style="{StaticResource DppmCardStyle}">
            <Grid>
                <Grid.RowDefinitions>
                    <RowDefinition Height="Auto"/>
                    <RowDefinition Height="*"/>
                    <RowDefinition Height="Auto"/>
                </Grid.RowDefinitions>

                <TextBlock Grid.Row="0" Text="零不良抽样评估" FontSize="14" FontWeight="SemiBold" Margin="0,0,0,12"/>

                <StackPanel Grid.Row="1" Margin="0,0,0,16">
                    <!-- 未填目标时的蓝色提示（有目标时隐藏） -->
                    <TextBlock x:Name="DppmZeroPromptText" Text="请填写抽样目标" Foreground="#1D4ED8" FontSize="15" FontWeight="SemiBold" Margin="0,0,0,10"/>

                    <!-- 浅蓝提醒条 -->
                    <Border Background="{DynamicResource DppmInfoBgBrush}" BorderBrush="{DynamicResource DppmInfoBorderBrush}" BorderThickness="1" CornerRadius="6" Padding="10,7" Margin="0,0,0,10">
                        <TextBlock Text="须观察到 0 件不良；零不良不等于零风险。" Foreground="#1E40AF" FontSize="12"/>
                    </Border>

                    <TextBlock Text="沿用模板的泊松 (Garwood) 置信区间，适用于低不良率近似。检验总数和抽样建议最多 10¹² 件。"
                               Foreground="#64748B" FontSize="12" TextWrapping="Wrap"/>
                </StackPanel>

                <!-- 与左卡齐平的底部一体化指标条 -->
                <Border Grid.Row="2" Style="{StaticResource DppmKpiStripStyle}">
                    <Grid>
                        <Grid.ColumnDefinitions>
                            <ColumnDefinition Width="0.8*"/>
                            <ColumnDefinition Width="Auto"/>
                            <ColumnDefinition Width="1.2*"/>
                            <ColumnDefinition Width="Auto"/>
                            <ColumnDefinition Width="1.2*"/>
                        </Grid.ColumnDefinitions>
                        <StackPanel Grid.Column="0">
                            <TextBlock Text="目标 DPPM" FontSize="11" Foreground="#64748B"/>
                            <TextBlock x:Name="DppmZeroTargetText" FontSize="14" FontWeight="SemiBold" Typography.NumeralAlignment="Tabular" Margin="0,3,0,0"/>
                        </StackPanel>
                        <Rectangle Grid.Column="1" Width="1" Fill="{DynamicResource DppmDividerBrush}" Margin="12,2"/>
                        <StackPanel Grid.Column="2">
                            <TextBlock Text="建议抽样数 (n)" FontSize="11" Foreground="#64748B"/>
                            <TextBlock x:Name="DppmZeroSampleText" FontSize="14" FontWeight="SemiBold" Typography.NumeralAlignment="Tabular" Margin="0,3,0,0"/>
                        </StackPanel>
                        <Rectangle Grid.Column="3" Width="1" Fill="{DynamicResource DppmDividerBrush}" Margin="12,2"/>
                        <StackPanel Grid.Column="4">
                            <TextBlock Text="判定基准" FontSize="11" Foreground="#64748B"/>
                            <TextBlock Text="观察到 0 件不良" FontSize="14" FontWeight="SemiBold" Margin="0,3,0,0"/>
                        </StackPanel>
                    </Grid>
                </Border>
            </Grid>
        </Border>
    </Grid>

    <!-- 4. 下部批次记录卡片（DataGrid 仅横向分割线 + 底部紧贴结构化汇总栏） -->
    <Border Grid.Row="3" Style="{StaticResource DppmCardStyle}">
        <!-- 结构：
             Row 0: 左侧 [批次记录 + 共 N 批次胶囊] | 右侧 [加载批次记录] [保存批次记录]
             Row 1: 文件路径状态行（尚未选定保存文件 + 选择文件按钮）
             Row 2: 左侧 [全表置信水平(%) + 输入框 + 双击或按 F2 编辑提示] | 右侧 [删除选中(红框)]
             Row 3: DataGrid（GridLinesVisibility="Horizontal", RowHeight="42"）+ 底部紧贴汇总 Border
        -->
    </Border>
</Grid>
```

---

## 四、`WorkbenchWpf.ps1` 交互补齐与回归检查

完成 XAML 重排后，只需在 `app/WorkbenchWpf.ps1` 补齐以下 5 个细节，就能让界面呈现和视觉稿一致的完成度：

1. **置信度快捷按钮高亮联动**：在 `DppmConfidenceBox` 的 `TextChanged` 与 4 个预设按钮的 `Click` 回调中，统一刷新按钮 `Tag`（当输入值精确等于 `60`、`90`、`95`、`99` 时对应按钮设 `Tag = 'Active'`，其余清空），解决当前输入 `99` 后 `99%` 按钮无选中反馈的问题。
2. **数值格式化与语义着色**：
   * 检验总数与建议抽样量统一用 `"{0:N0}"` 显示千分位（如 `100,000`、`≥ 921,035 件`），不良率与 DPPM 固定小数位数。
   * 单批次判定区与 `DataGrid` 的 `点估计判定` 列增加状态属性（如 `VerdictState = 'Pass' | 'Fail'`），用 `DataTrigger` 切换绿底 `✓ 合格` 与黄/红底 `⚠ 超标` / `无法证明达标`。
3. **表格行内 `编辑 / 删除` 与底部结构化汇总**：
   * `操作` 列的 `编辑` 按钮直接聚焦当前行第一个可编辑列并调用 `$grid.BeginEdit()`；`删除` 按钮从绑定的 `ObservableCollection` 中移除 `$sender.DataContext` 并重算汇总。
   * 累计汇总栏改为横向分段拼接：`累计汇总：N 个批次`、`总检验数`、`总不良数`、`平均不良率`、`平均 DPPM`、`达标率：xx.x% (达标/总批)`；无记录时保持清晰占位。
4. **文件路径提示行与空状态**：将原“尚未选定保存文件”文案绑定回第二行，并紧邻放置一个轻量 `选择文件` 按钮（直接复用原有打开/另存对话框逻辑）；空表时保留居中 `暂无批次记录` 提示层。
5. **自动化回归验证**：改动完成后运行 `tests/wpf/dppm-ui-test.ps1` 与 `tests/wpf/theme-test.ps1`，重点确认所有 `FindName` 控件名未断链、明暗主题切换无文字与背景撞色。