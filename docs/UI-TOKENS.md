# 界面令牌与控件参数（改页面看这一页）

> 目标：页面里不再出现「散落的 12 / 96 / 30」这类魔法数字。所有尺寸、间距、字号、圆角集中在
> `Themes/DesignTokens.xaml`（XAML 侧）与 `Services/UiTokens.cs`（C# 侧读取入口）。

## 1. 令牌文件在哪

| 位置 | 作用 |
|---|---|
| `Themes/DesignTokens.xaml` | 唯一的数值来源，已在 `App.xaml` 里 Merge |
| `Services/UiTokens.cs` | C# 动态生成控件时读取令牌：`UiTokens.D("W_ComboSm", 84)` |
| `Controls/NumberUnitBox.xaml(.cs)` | 数值+单位控件的尺寸参数（见第 4 节） |

## 2. 常用令牌一览

### 间距（8pt 栅格）

| 令牌 | 值 | 用在哪 |
|---|---|---|
| `Space1` | 4 | 图标与文字之间 |
| `Space2` | 6 | 标签与控件之间 |
| `Space3` | 8 | 同一行两个字段之间 |
| `Space4` | 12 | 卡片之间、卡片内边距 |
| `Space5` | 16 | 大区块之间 |
| `CardMargin` | `0,0,0,12` | 卡片外边距（左栏纵向排列） |
| `CardMarginRight` | `0,0,8,12` | 并排卡片（时基 / 采样） |
| `CardPadding` | `12` | 卡片内边距 |
| `CardHeaderGap` | `0,0,0,12` | 卡片标题与内容的间距 |

### 圆角 / 描边

| 令牌 | 值 |
|---|---|
| `R_Card` | 10（卡片圆角） |
| `R_Field` | 8（输入框圆角） |
| `R_Border` | 1（描边粗细） |

### 控件高度

| 令牌 | 值 | 用在哪 |
|---|---|---|
| `H_Field` | 32 | 标准输入框 / 下拉 |
| `H_FieldSm` | 30 | 通道行、测量行里的紧凑控件 |
| `H_Button` | 34 | 主要按钮 |

### 控件宽度

| 令牌 | 值 | 用在哪 |
|---|---|---|
| `W_ComboXs` | 52 | 极短下拉（单位、C1/C2） |
| `W_ComboSm` | 84 | 通用下拉（耦合/探头/触发源） |
| `W_ComboMd` | 104 | 中等下拉 |
| `W_ComboLg` | 150 | 测量参数下拉 |
| `W_InputSm` | 96 | 通道行数值框 |
| `W_InputMd` | 116 | 默认数值框 |
| `W_InputLg` | 210 | 时基/触发电平这类需要长数字的框（配合 Stretch） |

### 通道行 / 测量行

| 令牌 | 值 | 用在哪 |
|---|---|---|
| `W_RowNumber` | 132 | 通道行「垂直 / 偏移」拉伸上限 |
| `W_RowCombo` | 118 | 通道行「带宽」拉伸上限 |
| `W_MeasureValue` | 118 | 测量项读数列宽 |
| `W_MeasureBtn` | 30 | 测量项 ✕ |
| `W_MeasureMove` | 26 | 测量项 ↑ ↓ |
| `W_MeasureGrip` | 18 | 测量项拖动把手 |

### 字号

| 令牌 | 值 | 用在哪 |
|---|---|---|
| `F_Caption` | 12 | 辅助说明（Meta） |
| `F_Label` | 12.5 | 字段标签（Label） |
| `F_Body` | 13.5 | 卡片标题、输入框正文 |
| `F_Unit` | 12 | 单位下拉 |

## 3. 常见改法（改一个数就生效）

| 想改什么 | 改哪个令牌 |
|---|---|
| 卡片之间更松/更紧 | `CardMargin` |
| 卡片内容更透气 | `CardPadding` |
| 卡片圆角更圆 | `R_Card` |
| 所有输入框变高 | `H_Field` |
| 通道行控件变矮 | `H_FieldSm` |
| 通道行两个数值框更宽 | `W_RowNumber` |
| 通道行下拉更宽 | `W_RowCombo` / `W_ComboMd` |
| 数值框里的数字区更宽 | `N_NumberW`（见第 4 节） |
| 单位下拉更宽（避免 kHz 截断） | `N_UnitW` |
| 整体字号偏大/偏小 | `F_Body` / `F_Label` / `F_Caption` |
| 测量项读数列更宽 | `W_MeasureValue` |

> C# 里动态生成的控件（通道行、测量项行）已经改成 `UiTokens.D("令牌名", 默认值)`，第二个参数只是保险，正常走令牌。

## 4. NumberUnitBox（数值 + 单位）参数

以前只能给整体 `Width`，现在数字区和单位区分别可控：

| 属性 | 默认 | 说明 |
|---|---|---|
| `NumberWidth` | 64 | 数字区最小宽度（px） |
| `UnitWidth` | 52 | 单位下拉宽度（px） |
| `UnitMinWidth` | 40 | 单位下拉最小宽度，防 `kHz/deg` 被截断 |
| `FieldHeight` | 32 | 控件高度（数字框与单位框同高） |
| `NumberFontSize` | 13.5 | 数字字号 |
| `UnitFontSize` | 12 | 单位字号 |
| `Width`（可选） | 自动 | 不写时 = `NumberWidth + UnitWidth + 2`；写了就以 `Width` 为准 |
| `HorizontalAlignment="Stretch"` | — | 用于要在网格里铺满的场景（时基/采样卡），此时不再自动定宽 |

示例：

```xml
<!-- 紧凑：数字 56 + 单位 46 -->
<ctrl:NumberUnitBox NumberWidth="56" UnitWidth="46" FieldHeight="30" .../>

<!-- 需要长数字：数字 90、单位 52，总宽自动 144 -->
<ctrl:NumberUnitBox NumberWidth="90" UnitWidth="52" .../>

<!-- 铺满所在列（时基频率） -->
<ctrl:NumberUnitBox MaxWidth="{StaticResource W_InputLg}" HorizontalAlignment="Stretch" .../>
```

## 5. 还可以继续清的地方（后续）

- `MainWindow.xaml` 里仍有少量行内 `Margin="0,0,10,6"` 之类的手写间距，可逐步换成 `Space*`。
- 独立窗口 `SignalGeneratorWindow.xaml` / `PresetEditorWindow.cs` / `UiSettingsWindow.cs` 仍有自己的尺寸常量，建议下一轮一起并入令牌。
- 颜色目前分散在 `MainWindow.xaml` 顶部的一批 `SolidColorBrush`，若要做暗色主题，下一步应把它们也令牌化（`C_Surface` / `C_Text` / `C_Border` …）。
