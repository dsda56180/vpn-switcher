using System;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace VPNSwitcher;

public class AddConnectionForm : Form
{
    private readonly ComboBox _cboKind;
    private readonly TextBox _txtName, _txtGateway, _txtUser, _txtPwd;
    private readonly CheckBox _chkShowPwd;
    private readonly Label _lblError, _lblHint;
    private readonly Button _btnSave, _btnCancel;
    private readonly Func<string, string, string, string, string, Task<string>> _onSubmit;

    /// <param name="onSubmit">参数为 kind("uni"/"inode"), name, gateway, user, password；返回 OK: 或 ERR: 前缀字符串</param>
    public AddConnectionForm(string initialKind, Func<string, string, string, string, string, Task<string>> onSubmit)
    {
        _onSubmit = onSubmit;
        Text = "新增 VPN 连接 - VPN 切换器";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = true;
        ClientSize = new Size(480, 330);
        Font = new Font("Microsoft YaHei UI", 9F);

        _cboKind = new ComboBox
        {
            Location = new Point(95, 18), Width = 250, DropDownStyle = ComboBoxStyle.DropDownList
        };
        _cboKind.Items.AddRange(new object[] { "UniVPN 项目", "iNode 场景" });
        _cboKind.SelectedIndex = initialKind == "inode" ? 1 : 0;
        _cboKind.SelectedIndexChanged += (s, e) => UpdateHint();
        Controls.Add(new Label { Text = "连接类型：", Location = new Point(20, 21), AutoSize = true });
        Controls.Add(_cboKind);

        _txtName = AddRow("名称：", 58, "", "例如：新项目A");
        _txtGateway = AddRow("网关地址：", 96, "", "IP 或域名，可带端口");
        _txtUser = AddRow("用户名：", 134, "", "登录账号");

        Controls.Add(new Label { Text = "密码：", Location = new Point(20, 175), AutoSize = true });
        _txtPwd = new TextBox { Location = new Point(95, 172), Width = 260, PasswordChar = '●', UseSystemPasswordChar = true };
        _txtPwd.UseSystemPasswordChar = false; // 使用 PasswordChar 兼容所有主题
        Controls.Add(_txtPwd);
        _chkShowPwd = new CheckBox { Text = "显示", Location = new Point(364, 173), AutoSize = true };
        _chkShowPwd.CheckedChanged += (s, e) => _txtPwd.PasswordChar = _chkShowPwd.Checked ? '\0' : '●';
        Controls.Add(_chkShowPwd);

        _lblHint = new Label { Location = new Point(20, 208), Size = new Size(440, 34), ForeColor = Color.DimGray };
        Controls.Add(_lblHint);
        UpdateHint();

        _lblError = new Label { Location = new Point(20, 246), Size = new Size(440, 38), ForeColor = Color.Firebrick };
        Controls.Add(_lblError);

        _btnSave = new Button { Text = "保存连接", Location = new Point(266, 290), Width = 96, DialogResult = DialogResult.None };
        _btnSave.Click += async (s, e) => await SubmitAsync();
        _btnCancel = new Button { Text = "取消", Location = new Point(372, 290), Width = 84, DialogResult = DialogResult.Cancel };
        Controls.Add(_btnSave);
        Controls.Add(_btnCancel);
        CancelButton = _btnCancel;
        AcceptButton = _btnSave;
    }

    private TextBox AddRow(string label, int y, string initial, string placeholder)
    {
        Controls.Add(new Label { Text = label, Location = new Point(20, y + 3), AutoSize = true });
        var tb = new TextBox { Location = new Point(95, y), Width = 350, Text = initial };
        Controls.Add(tb);
        return tb;
    }

    private void UpdateHint()
    {
        bool uni = _cboKind.SelectedIndex == 0;
        _lblHint.Text = uni
            ? "UniVPN 默认端口 10443；密码由厂家内核加密写入，无需打开官方界面。"
            : "iNode 默认端口 10444；保存时需一次管理员（UAC）授权以写入 iNode 配置目录。";
    }

    private async Task SubmitAsync()
    {
        _lblError.Text = "";
        string kind = _cboKind.SelectedIndex == 1 ? "inode" : "uni";
        string name = _txtName.Text.Trim(), gw = _txtGateway.Text.Trim(), user = _txtUser.Text.Trim(), pwd = _txtPwd.Text;
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(gw) || string.IsNullOrEmpty(user) || string.IsNullOrEmpty(pwd))
        {
            _lblError.Text = "请完整填写名称、网关地址、用户名和密码。";
            return;
        }
        _btnSave.Enabled = false; _btnCancel.Enabled = false;
        _btnSave.Text = "保存中…";
        string res;
        try { res = await Task.Run(() => _onSubmit(kind, name, gw, user, pwd)); }
        catch (Exception ex) { res = "ERR: " + ex.Message; }
        _btnSave.Enabled = true; _btnCancel.Enabled = true;
        _btnSave.Text = "保存连接";
        _txtPwd.Text = "";

        if (res != null && res.StartsWith("OK:"))
        {
            DialogResult = DialogResult.OK;
            Close();
        }
        else
        {
            _lblError.Text = res != null && res.StartsWith("ERR:") ? res.Substring(4) : (res ?? "保存失败");
        }
    }
}
