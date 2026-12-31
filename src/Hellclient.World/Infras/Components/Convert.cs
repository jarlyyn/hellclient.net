using System.Text;
using Hellclient.World.Helpers;
using Hellclient.World.Types;
using Hellclient.World.Utils;

namespace Hellclient.World.Infras.Components;

public interface IConvert
{
    public string Charset { get; set; }
    public event EventHandler<Line>? OnLine;
    public byte[] GetBuffer();
    //废弃
    public void SendPrompt();
    public void Publish();
    //废弃
    public void PublishPrompt();
    public void AppendBuffer(byte data);
    public void AddAnsi(string data);
    public string LastAnsi { get; set; }
    public void Reset();
}
public class Convert : IConvert
{
    public const int MaxLineBytes = 1024 * 1024;
    private const int RetainedBufferBytes = 64 * 1024;
    private bool _discardingLine;

    public void SendPrompt()
    {
        // OnPrompt?.Invoke(this, PromptLine ?? EmptyLine);
    }
    public string Charset { get; set; } = CharsetUtil.UTF8;
    public List<byte> _buffer = new List<byte>();
    private Word? Style { get; set; }
    public event EventHandler<Line>? OnLine;
    private List<AnsiLine> PendingLines { get; set; } = new();
    public string LastAnsi { get; set; } = "";
    public void AddAnsi(string data)
    {
        var lineStyle = AnsiHelpers.Parse(data, Style);
        if (lineStyle is not null)
        {
            lineStyle.Line.Type = Line.LineTypeReal;
            PendingLines.Add(new AnsiLine(lineStyle.Line, data));
            if (PendingLines.Count == 1)
            {
                ExecLines();
            }
        }
    }
    private void ExecLines()
    {
        while (PendingLines.Count > 0)
        {
            var current = PendingLines[0];
            PendingLines.RemoveAt(0);
            LastAnsi = current.Ansi;
            OnLine?.Invoke(this, current.Line);
        }
    }
    public byte[] GetBuffer()
    {
        return _buffer.ToArray();
    }
    public void AppendBuffer(byte data)
    {
        if (_discardingLine) return;
        if (_buffer.Count >= MaxLineBytes)
        {
            ClearBuffer();
            _discardingLine = true;
            return;
        }
        _buffer.Add(data);
    }
    public void PublishPrompt()
    {
    }
    public void Reset()
    {
        Style = null;
        LastAnsi = "";
        ClearBuffer();
        _discardingLine = false;
    }
    public void Publish()
    {
        if (_discardingLine)
        {
            _discardingLine = false;
            return;
        }
        var data = CharsetUtil.ToUtf8(Charset, _buffer.ToArray());
        ClearBuffer();
        AddAnsi(data);
    }
    private void ClearBuffer()
    {
        _buffer.Clear();
        if (_buffer.Capacity > RetainedBufferBytes) _buffer.TrimExcess();
    }
}
