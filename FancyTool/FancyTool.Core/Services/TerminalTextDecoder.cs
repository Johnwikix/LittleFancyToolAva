using System.Text;

namespace FancyToolAva.Services;

/// <summary>
/// 字节流可能在多字节字符中间被拆开。每条连接、每种接收编码独占一份状态，
/// 由该连接的分帧器串行调用。前缀与有效正文一次写入，半个字符不产生空日志。
/// </summary>
internal sealed class TerminalTextDecoder(Encoding encoding, string prefix = "")
{
    private readonly Decoder _decoder = encoding.GetDecoder();

    public string Decode(byte[] bytes, bool flush = false)
    {
        int count = _decoder.GetCharCount(bytes, flush);
        if (count == 0)
        {
            _decoder.GetChars(bytes, Span<char>.Empty, flush);
            return string.Empty;
        }

        return string.Create(prefix.Length + count, (prefix, decoder: _decoder, bytes, flush),
            static (destination, state) =>
            {
                state.prefix.AsSpan().CopyTo(destination);
                state.decoder.GetChars(state.bytes, destination[state.prefix.Length..], state.flush);
            });
    }
}
