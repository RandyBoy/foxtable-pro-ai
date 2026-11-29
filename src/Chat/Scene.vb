Imports System.Globalization
Imports System.Text

Namespace AI

    ''' 谁在问: 用户名和角色。默认取狐表登录用户, ProAI.SetUser 可以指定 (如移动端代答)。
    Friend NotInheritable Class Who
        Public ReadOnly Name As String
        Public ReadOnly Roles As List(Of String)

        Public Sub New(name As String, roles As IEnumerable(Of String))
            Me.Name = If(name, "")
            Me.Roles = SplitRoles(roles)
        End Sub

        ''' SetUser 判定换人用: 用户名或角色变了就是另一个人。
        Public ReadOnly Property Key As String
            Get
                Return Name & "|" & String.Join(",", Roles.Select(Function(r) r.ToLowerInvariant()).OrderBy(Function(r) r, StringComparer.Ordinal))
            End Get
        End Property

        Public Function HasAnyRole(roles As IEnumerable(Of String)) As Boolean
            Return roles.Any(Function(r) Me.Roles.Contains(r, StringComparer.OrdinalIgnoreCase))
        End Function

        ''' 角色名拆开去重: 每项里还可以用逗号、分号分隔 (狐表的 User.Roles 就是 "经理,财务")。
        Public Shared Function SplitRoles(items As IEnumerable(Of String)) As List(Of String)
            Dim res As New List(Of String)
            If items Is Nothing Then Return res
            For Each entry In items
                If entry Is Nothing Then Continue For
                For Each r In entry.Split({","c, "，"c, ";"c, "；"c, "|"c}, StringSplitOptions.RemoveEmptyEntries)
                    Dim t = r.Trim()
                    If t <> "" AndAlso Not res.Contains(t, StringComparer.OrdinalIgnoreCase) Then res.Add(t)
                Next
            Next
            Return res
        End Function

        ''' 狐表当前登录用户。只在界面线程上调用。
        Public Shared Function FromFoxtable() As Who
            Try
                Dim u = Fx.Global("User")
                Return New Who(Fx.GetStr(u, "Name"), {TryCast(Fx.TryGet(u, "Roles"), String)})
            Catch
                Return New Who("", Nothing)
            End Try
        End Function
    End Class

    ''' 用户在看什么: 给 AI 的现场内容 (窗口、表、行), 和面板底部给用户看的名称。
    Friend NotInheritable Class SceneLocation
        ''' 给 AI 的, 一行一项 ("- 面板所在窗口: …"); 没有可说的为空串
        Public Text As String = ""
        ''' 面板底部显示的, 如 "订单管理 · 订单 · D2026112901"; 为空不显示
        Public Label As String = ""
    End Class

    ''' 当前现场: 今天的日期、谁在问、用户在看什么 (面板在哪个窗口、当前表的当前行和选中行)。每轮开始时在界面线程上读。
    ''' 行数据只给这个用户放行的表和列。用户在看什么也可以由开发者指定 (ProAI.SetScene)。
    ''' 现场附在用户消息里, 变了才再给一次 (ChatSession.WithScene), 不放进系统提示词: 日期每天变、提问的人每人不同、
    ''' 点选随时会变, 放在系统提示词里会让整段历史的前缀缓存失效, 不同用户、不同日子也共用不了系统提示词和工具定义。
    Friend NotInheritable Class Scene

        Private Const MAX_SELECTED_ROWS As Integer = 10
        Private Const MAX_LABEL_VALUE As Integer = 24

        ''' 完整的一份现场, 总有日期这一行。who 为 Nothing 时不给提问的人; location: 用户在看什么 (Locate 或开发者指定的)。
        ''' 只给用户名不给角色: 权限已经体现在能用的表、列、工具和技能里, 模型不需要知道角色。
        Public Shared Function Compose(today As Date, who As Who, location As String) As String
            Dim sb As New StringBuilder()
            sb.Append("- 今天: ").Append(today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append(" ").
               AppendLine(CultureInfo.GetCultureInfo("zh-CN").DateTimeFormat.GetDayName(today.DayOfWeek))
            If who IsNot Nothing Then sb.Append("- 提问的人: ").AppendLine(If(who.Name = "", "(未登录)", Clean(who.Name)))
            If Not String.IsNullOrEmpty(location) Then
                sb.Append(location)
                If Not location.EndsWith(vbLf, StringComparison.Ordinal) Then sb.AppendLine()
            End If
            Return sb.ToString()
        End Function

        ''' 内置规则: 面板所在窗口和用户正在看的表、行。
        Public Shared Function Locate(windowName As String, tables As List(Of TableInfo)) As SceneLocation
            Dim sb As New StringBuilder()
            Dim label As New List(Of String)
            If Not String.IsNullOrEmpty(windowName) Then
                sb.Append("- 面板所在窗口: ").AppendLine(Clean(windowName))
                label.Add(Clean(windowName))
            End If
            Try
                AppendCurrentTable(sb, label, tables)
            Catch
                ' 主界面没有表或读不到时略过
            End Try
            Return New SceneLocation With {.Text = sb.ToString(), .Label = String.Join(" · ", label)}
        End Function

        ''' 主界面当前表的 DataTable 名; 没有或读不到时为 Nothing。
        Public Shared Function CurrentTableName() As String
            Try
                Dim t = Fx.Global("CurrentTable")
                If t Is Nothing Then Return Nothing
                Dim dt = Fx.Get(t, "DataTable")
                Return If(dt Is Nothing, Nothing, Fx.GetStr(dt, "Name"))
            Catch
                Return Nothing
            End Try
        End Function

        ''' 开发者给的现场内容: 统一换行, 去掉能冒充现场边界的标签。开发者写的内容可信, 其余照原样。
        Public Shared Function FromDeveloper(text As String) As String
            If String.IsNullOrWhiteSpace(text) Then Return ""
            Dim s = text.Replace(vbCrLf, vbLf).Replace(vbCr, vbLf).Trim(ChrW(10), " "c)
            Return Unfence(s) & vbLf
        End Function

        ' 现场边界的标签 (含 "< /当前现场 >" 这类带空格的写法)
        Private Shared ReadOnly Fence As New System.Text.RegularExpressions.Regex("<(\s*/?\s*当前现场\s*)>")

        ''' 把能冒充现场边界的 <当前现场>、</当前现场> 换成 ‹当前现场›; 其余尖括号照原样, 不改动数据。
        Public Shared Function Unfence(s As String) As String
            If String.IsNullOrEmpty(s) Then Return If(s, "")
            Return Fence.Replace(s, "‹$1›")
        End Function

        ''' 开发者给的显示名称: 一行。
        Public Shared Function LabelFromDeveloper(text As String) As String
            If text Is Nothing Then Return ""
            Return text.Replace(vbCrLf, " ").Replace(vbLf, " ").Replace(vbCr, " ").Trim()
        End Function

        ' 去掉换行、拆掉现场边界的标签: 换行会打乱现场的格式, </当前现场> 能冒充用户的话。
        ' 只换标签, 不动别的尖括号: 行里的值模型会拿去当查询条件, 改了就对不上库里的数据
        Private Shared Function Clean(s As String) As String
            Return Unfence(s.Replace(vbCrLf, " ").Replace(vbLf, " ").Replace(vbCr, " ")).Trim()
        End Function

        Private Shared Sub AppendCurrentTable(sb As StringBuilder, label As List(Of String), tables As List(Of TableInfo))
            If tables Is Nothing Then Return
            Dim t = Fx.Global("CurrentTable")
            If t Is Nothing Then Return
            Dim dt = Fx.Get(t, "DataTable")
            If dt Is Nothing Then Return
            Dim info = tables.FirstOrDefault(Function(x) x.Name = Fx.GetStr(dt, "Name"))
            If info Is Nothing Then Return ' 没放行的表, 连表名也不说
            Dim tableName = Fx.GetStr(t, "Name")
            sb.Append("- 用户正在看的表: ").Append(info.Display)
            If tableName <> info.Name Then sb.Append(" (窗口里的表 ").Append(tableName).Append(")")
            sb.AppendLine()
            label.Add(If(String.IsNullOrEmpty(info.Caption), info.Name, info.Caption))
            Dim rows = Fx.Get(t, "Rows")
            Dim count = CInt(Fx.Get(rows, "Count"))
            If count = 0 Then
                sb.AppendLine("  (表里没有行)")
                Return
            End If
            Dim top = CInt(Fx.Get(t, "TopPosition"))
            Dim bottom = CInt(Fx.Get(t, "BottomPosition"))
            Dim pos = CInt(Fx.Get(t, "Position"))
            If top > bottom Then
                Dim x = top : top = bottom : bottom = x
            End If
            top = Math.Max(0, top) : bottom = Math.Min(count - 1, bottom)
            Dim selected = bottom - top + 1
            If selected > 1 Then
                sb.Append("  选中了 ").Append(selected).Append(" 行")
                If selected > MAX_SELECTED_ROWS Then sb.Append(", 下面只列前 ").Append(MAX_SELECTED_ROWS).Append(" 行")
                sb.AppendLine(":")
                For i = top To Math.Min(bottom, top + MAX_SELECTED_ROWS - 1)
                    sb.Append("  - ").AppendLine(RowText(RowAt(rows, i), info))
                Next
                label.Add("选中 " & selected & " 行")
            ElseIf pos >= 0 AndAlso pos < count Then
                Dim parts = RowParts(RowAt(rows, pos), info)
                sb.Append("  当前行: ").AppendLine(String.Join(", ", parts.Select(Function(p) p.Key & "=" & p.Value)))
                ' 底部显示当前行的第一个值 (通常是单号、名称), 太长截断
                If parts.Count > 0 Then
                    Dim v = parts(0).Value
                    label.Add(If(v.Length > MAX_LABEL_VALUE, v.Substring(0, MAX_LABEL_VALUE) & "…", v))
                End If
            End If
        End Sub

        Private Shared Function RowAt(rows As Object, index As Integer) As Object
            Return rows.GetType().GetProperty("Item", {GetType(Integer)}).GetValue(rows, New Object() {index})
        End Function

        Private Shared Function RowText(row As Object, info As TableInfo) As String
            Return String.Join(", ", RowParts(row, info).Select(Function(p) p.Key & "=" & p.Value))
        End Function

        ' 只列放行的列, 空值略去; 按列的顺序
        Private Shared Function RowParts(row As Object, info As TableInfo) As List(Of KeyValuePair(Of String, String))
            Dim dr = Fx.Get(row, "DataRow")
            Dim parts As New List(Of KeyValuePair(Of String, String))
            For Each c In info.Columns
                Dim v As Object
                Try
                    v = Fx.Item(dr, c.Name)
                Catch
                    Continue For
                End Try
                If v Is Nothing OrElse TypeOf v Is DBNull Then Continue For
                Dim s As String
                If TypeOf v Is Date Then
                    Dim d = DirectCast(v, Date)
                    s = d.ToString(If(d.TimeOfDay = TimeSpan.Zero, "yyyy-MM-dd", "yyyy-MM-dd HH:mm"), CultureInfo.InvariantCulture)
                ElseIf TypeOf v Is IFormattable Then
                    s = DirectCast(v, IFormattable).ToString(Nothing, CultureInfo.InvariantCulture)
                Else
                    s = v.ToString()
                End If
                ' 值是用户录的数据
                s = Clean(s)
                If s = "" Then Continue For
                If s.Length > 60 Then s = s.Substring(0, 60) & "…"
                parts.Add(New KeyValuePair(Of String, String)(c.Name, s))
            Next
            Return parts
        End Function
    End Class
End Namespace
