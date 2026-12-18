using System.Collections.Specialized;

namespace NTLauncher;

internal static class ClipboardTransfer
{
    // 系统持有数据，收起窗口后仍可粘贴。沿用截图和录屏原有的剪贴板占用重试策略。
    internal static void Write(object value) => Clipboard.SetDataObject(value, true, 6, 80);

    internal static void CopyFile(string path, Action<object>? write = null)
    {
        var files = new DataObject();
        files.SetFileDropList(new StringCollection { path });
        // 资源管理器和聊天输入框按文件列表接收，明确指定复制，粘贴时保留原文件。
        using var effect = new MemoryStream(BitConverter.GetBytes((int)DragDropEffects.Copy));
        files.SetData("Preferred DropEffect", false, effect);
        (write ?? Write)(files);
    }
}
