using System.Text;

namespace BotAgent.Model.Protocols;

/// <summary>
/// Pure streaming state machine splitting leading &lt;think&gt;...&lt;/think&gt; reasoning blocks
/// across arbitrary chunk boundaries without stripping literal tags appearing mid-prose.
/// </summary>
public sealed class ThinkTagStreamSplitter
{
    private enum State
    {
        Initial = 0,
        InsideThink = 1,
        PassThrough = 2,
    }

    private const string OpenTag = "<think>";
    private const string CloseTag = "</think>";

    private State _state = State.Initial;
    private int _thinkDepth;
    private readonly StringBuilder _buffer = new();

    public void Push(string? delta, Action<bool, string> emit)
    {
        ArgumentNullException.ThrowIfNull(emit);
        if (string.IsNullOrEmpty(delta)) return;

        if (_state == State.PassThrough)
        {
            emit(false, delta);
            return;
        }

        _buffer.Append(delta);
        DrainBuffer(emit);
    }

    public void Flush(Action<bool, string> emit)
    {
        ArgumentNullException.ThrowIfNull(emit);
        if (_buffer.Length == 0) return;

        var remaining = _buffer.ToString();
        _buffer.Clear();
        emit(_state == State.InsideThink, remaining);
    }

    public static (string? Reasoning, string? Content) SplitComplete(string? content, string? existingReasoning)
    {
        if (!string.IsNullOrEmpty(existingReasoning) || string.IsNullOrEmpty(content))
            return (existingReasoning, content);

        var reasoning = new StringBuilder();
        var visible = new StringBuilder();
        var splitter = new ThinkTagStreamSplitter();
        splitter.Push(content, (isReasoning, text) =>
        {
            if (isReasoning) reasoning.Append(text);
            else visible.Append(text);
        });
        splitter.Flush((isReasoning, text) =>
        {
            if (isReasoning) reasoning.Append(text);
            else visible.Append(text);
        });

        var extractedReasoning = reasoning.Length == 0 ? null : reasoning.ToString();
        var visibleText = visible.Length == 0 ? null : visible.ToString();
        return (extractedReasoning, visibleText);
    }

    private void DrainBuffer(Action<bool, string> emit)
    {
        while (_buffer.Length > 0)
        {
            if (_state == State.PassThrough)
            {
                emit(false, _buffer.ToString());
                _buffer.Clear();
                return;
            }

            if (_state == State.Initial)
            {
                if (!TryAdvanceInitial(emit)) return;
                continue;
            }

            if (!TryAdvanceInsideThink(emit)) return;
        }
    }

    private bool TryAdvanceInitial(Action<bool, string> emit)
    {
        var text = _buffer.ToString();
        var wsLen = 0;
        while (wsLen < text.Length && char.IsWhiteSpace(text[wsLen])) wsLen++;
        if (wsLen == text.Length) return false;

        var span = text.AsSpan(wsLen);
        if (span.Length < OpenTag.Length)
        {
            if (OpenTag.AsSpan(0, span.Length).Equals(span, StringComparison.OrdinalIgnoreCase))
                return false;

            _state = State.PassThrough;
            _buffer.Clear();
            emit(false, text);
            return false;
        }

        if (span[..OpenTag.Length].Equals(OpenTag.AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            _buffer.Remove(0, wsLen + OpenTag.Length);
            _state = State.InsideThink;
            _thinkDepth = 1;
            return true;
        }

        _state = State.PassThrough;
        _buffer.Clear();
        emit(false, text);
        return false;
    }

    private bool TryAdvanceInsideThink(Action<bool, string> emit)
    {
        var text = _buffer.ToString();
        var openIdx = text.IndexOf(OpenTag, StringComparison.OrdinalIgnoreCase);
        var closeIdx = text.IndexOf(CloseTag, StringComparison.OrdinalIgnoreCase);

        if (openIdx >= 0 && (closeIdx < 0 || openIdx < closeIdx))
        {
            var endIdx = openIdx + OpenTag.Length;
            emit(true, text[..endIdx]);
            _buffer.Remove(0, endIdx);
            _thinkDepth++;
            return true;
        }

        if (closeIdx >= 0)
        {
            if (_thinkDepth > 1)
            {
                var endIdx = closeIdx + CloseTag.Length;
                emit(true, text[..endIdx]);
                _buffer.Remove(0, endIdx);
                _thinkDepth--;
                return true;
            }

            if (closeIdx > 0) emit(true, text[..closeIdx]);
            _buffer.Remove(0, closeIdx + CloseTag.Length);
            _thinkDepth = 0;
            _state = State.Initial;
            return true;
        }

        var keep = Math.Max(TrailingPrefixLength(text, CloseTag), TrailingPrefixLength(text, OpenTag));
        var flushLen = text.Length - keep;
        if (flushLen > 0)
        {
            emit(true, text[..flushLen]);
            _buffer.Remove(0, flushLen);
        }
        return false;
    }

    private static int TrailingPrefixLength(string text, string tag)
    {
        var max = Math.Min(text.Length, tag.Length - 1);
        for (var len = max; len >= 1; len--)
        {
            if (text.AsSpan(text.Length - len).Equals(tag.AsSpan(0, len), StringComparison.OrdinalIgnoreCase))
                return len;
        }
        return 0;
    }
}
