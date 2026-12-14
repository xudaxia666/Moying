namespace NTLauncher;

internal sealed partial class CaptureTextForm
{
    private sealed class TranslationSettingsForm : Form
    {
        internal TranslationProfile? Saved { get; private set; }

        internal TranslationSettingsForm(TranslationEngine engine, TranslationProfile? saved)
        {
            Text = AppIdentity.Caption(TranslationProfile.Name(engine) + "设置");
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            ShowIcon = false;
            MinimizeBox = MaximizeBox = false;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            BackColor = Color.White;
            Font = new Font("Microsoft YaHei UI", 10);
            AutoScaleMode = AutoScaleMode.None;
            int Px(int n) => LogicalToDeviceUnits(n);
            int y = 18;
            Label Caption(string text, int height)
            {
                var label = new Label { Text = text, ForeColor = CaptureStyle.Muted, UseMnemonic = false };
                label.SetBounds(Px(24), Px(y), Px(440), Px(height));
                Controls.Add(label);
                y += height;
                return label;
            }
            TextBox Input(string name, string hint, string? value, bool password = false)
            {
                var label = Caption(name, 26);
                label.ForeColor = CaptureStyle.Ink;
                var panel = new Panel { BackColor = CaptureStyle.Paper };
                panel.SetBounds(Px(24), Px(y), Px(440), Px(39));
                var box = new TextBox
                {
                    AccessibleName = name, PlaceholderText = hint, Text = value ?? "", BorderStyle = BorderStyle.None,
                    UseSystemPasswordChar = password, BackColor = panel.BackColor, ForeColor = CaptureStyle.Ink
                };
                box.SetBounds(Px(10), (panel.Height - box.PreferredHeight) / 2, Px(420), box.PreferredHeight);
                panel.Controls.Add(box);
                panel.Click += (_, _) => box.Focus();
                Controls.Add(panel);
                y += 54;
                return box;
            }

            TextBox? appId = null, region = null, endpoint = null, model = null;
            switch (engine)
            {
                case TranslationEngine.Youdao:
                    Caption("使用有道智云已绑定文本翻译服务的应用。", 36);
                    appId = Input("应用 ID", "有道智云应用 ID", saved?.AppId);
                    break;
                case TranslationEngine.Baidu:
                    Caption("使用百度翻译开放平台的通用文本翻译服务。", 36);
                    appId = Input("APP ID", "百度翻译 APP ID", saved?.AppId);
                    break;
                case TranslationEngine.Microsoft:
                    Caption("使用 Azure Translator 资源的密钥和区域。", 36);
                    region = Input("区域", "例如 eastasia，全局资源可留空", saved?.Region);
                    break;
                case TranslationEngine.Google:
                    Caption("使用已启用 Cloud Translation API 的 Google Cloud 项目。", 36);
                    break;
                case TranslationEngine.Chat:
                    Caption("兼容 OpenAI Chat Completions，可填写以 /v1 结尾的基础地址或完整接口地址。", 54);
                    endpoint = Input("接口地址", "http://127.0.0.1:11434/v1", saved?.Endpoint);
                    model = Input("模型名称", "填写服务提供的模型 ID", saved?.Model);
                    break;
                case TranslationEngine.LibreTranslate:
                    Caption("兼容 LibreTranslate，基础地址会自动补全 /translate。", 36);
                    endpoint = Input("接口地址", "http://127.0.0.1:5000", saved?.Endpoint);
                    break;
            }
            var secret = Input(endpoint == null ? "密钥" : "密钥（可选）", "", saved?.Secret, true);
            if (endpoint != null && saved?.Secret.Length > 0)
            {
                // 修改目标地址时不能把之前的凭证带到新服务。
                endpoint.TextChanged += (_, _) => secret.Clear();
            }
            var message = Caption("配置由当前 Windows 账户加密保存。翻译可能消耗服务额度，保存时不会发送原文。", 56);
            var cancel = new TextAction("取消") { DialogResult = DialogResult.Cancel };
            var save = new TextAction("保存") { Primary = true };
            cancel.SetBounds(Px(269), Px(y), Px(90), Px(40));
            save.SetBounds(Px(368), Px(y), Px(96), Px(40));
            Controls.AddRange([cancel, save]);
            AcceptButton = save;
            CancelButton = cancel;
            ClientSize = new Size(Px(488), Px(y + 60));
            save.Click += (_, _) =>
            {
                var profile = new TranslationProfile
                {
                    Engine = engine, AppId = appId?.Text.Trim() ?? "", Secret = secret.Text.Trim(),
                    Endpoint = endpoint?.Text.Trim() ?? "", Model = model?.Text.Trim() ?? "", Region = region?.Text.Trim() ?? ""
                };
                try
                {
                    profile.Save();
                    Saved = profile;
                    DialogResult = DialogResult.OK;
                }
                catch (Exception ex)
                {
                    message.ForeColor = CaptureStyle.Red;
                    message.Text = ex is ArgumentException ? ex.Message : "无法保存配置，请检查当前用户的数据目录和加密权限。";
                }
            };
        }
    }
}
