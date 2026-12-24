using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;

namespace KeyNest.App.Services;

/// <summary>コピーした値を一定時間後に自動消去するクリップボード操作。</summary>
public sealed class ClipboardService
{
    private readonly DispatcherTimer _timer = new();
    private string? _copied;
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(3);

    public ClipboardService()
    {
        _timer.Tick += (_, _) => ClearIfUnchanged();
    }

    /// <summary>
    /// Windows のクリップボード履歴（Win+V）・クラウド同期・監視ツールに残さない指定を付ける。
    /// 履歴に入った値は、クリップボードを消去しても残り続けるため。
    /// </summary>
    private static DataObject CreateDataObject(string text)
    {
        var data = new DataObject();
        data.SetText(text);
        data.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream(new byte[4]));
        data.SetData("CanIncludeInClipboardHistory", new MemoryStream(new byte[4])); // DWORD の 0 = 不可
        data.SetData("CanUploadToCloudClipboard", new MemoryStream(new byte[4]));
        return data;
    }

    public bool Copy(string text, int clearAfterSeconds)
    {
        if (string.IsNullOrEmpty(text)) return false;
        try
        {
            Clipboard.SetDataObject(CreateDataObject(text), copy: true);
        }
        catch (COMException)
        {
            return false; // 他のアプリがクリップボードを開いている
        }

        _timer.Stop();
        _copied = text;
        if (clearAfterSeconds > 0)
        {
            _timer.Interval = TimeSpan.FromSeconds(clearAfterSeconds);
            _timer.Start();
        }
        return true;
    }

    /// <summary>ユーザーが別のものをコピーしていたら消さない。</summary>
    public void ClearIfUnchanged()
    {
        _timer.Stop();
        if (_copied is null) return;
        try
        {
            if (Clipboard.ContainsText() && Clipboard.GetText() == _copied)
                Clipboard.Clear();
        }
        catch (COMException)
        {
            // 他のアプリが開いていて消せなかった。値を残したままにしないよう、少し待ってやり直す
            _timer.Interval = RetryInterval;
            _timer.Start();
            return;
        }
        _copied = null;
    }
}
