using System.Buffers;
using System.Text;

namespace BoostSSH.Terminal;

/// <summary>
/// Bounds the control-sequence prologues that XTerm.NET 3.0.7 otherwise accumulates
/// without a limit. Payloads retain the library's own OSC/DCS/graphics limits.
/// Normal input is passed through unchanged, including controls inside a prologue.
/// </summary>
internal sealed class TerminalSequenceGuard
{
    internal delegate void WriteBytes(ReadOnlySpan<byte> data);
    private const int MaxHeaderCharacters = 1024;
    private const int MaxCollectedCharacters = 16;
    private const int MaxParameters = 64;
    private const int MaxSubParameters = 256;

    private enum State
    {
        Ground, Escape, EscapeIntermediate, CsiEntry, CsiParam, CsiIntermediate, CsiIgnore,
        Osc, DcsEntry, DcsParam, DcsIntermediate, DcsIgnore, DcsPayload, ApcPayload, SosPm,
        DiscardEscape, DiscardCsi, DiscardDcs
    }

    private enum Output { Pass, Drop, Cancel }
    private State state;
    private int headerCharacters, collectedCharacters, parameters, subParameters;
    // Decode only to track syntax. Forward the original bytes, never a re-encoding.
    // This matches the pinned parser's Rune decoder, including invalid UTF-8 and C1.
    private readonly byte[] pending = new byte[4];
    private int pendingCount;
    private bool pendingSent;
    private XTerm.Terminal? target;
    private WriteBytes? terminalWriter;

    internal bool InGround => state == State.Ground;

    internal void Write(XTerm.Terminal terminal, ReadOnlySpan<byte> data)
    {
        // Cache the adapter: the terminal's ordinary Feed path allocates no
        // delegate per read. The same bounded grammar also protects projections.
        if (!ReferenceEquals(target, terminal))
        {
            target = terminal;
            terminalWriter = terminal.Write;
        }
        Write(terminalWriter!, data);
    }

    internal void Write(WriteBytes write, ReadOnlySpan<byte> data)
    {
        if (pendingCount != 0)
        {
            Span<byte> joined = stackalloc byte[4];
            int held = pendingCount;
            pending.AsSpan(0, held).CopyTo(joined);
            int take = Math.Min(data.Length, joined.Length - held);
            data[..take].CopyTo(joined[held..]);
            var available = joined[..(held + take)];
            if (Rune.DecodeFromUtf8(available, out var rune, out int consumed) == OperationStatus.NeedMoreData)
            {
                if (pendingSent && take != 0) write(data[..take]);
                Stash(available);
                return;
            }
            pendingCount = 0;
            Emit(write, Step(rune.Value), available[(pendingSent ? held : 0)..consumed]);
            pendingSent = false;
            // A held valid prefix belongs to the decoded rune or maximal invalid
            // subsequence, so only the bytes consumed from this call advance it.
            data = data[Math.Max(0, consumed - held)..];
        }

        int start = 0, index = 0;
        while (index < data.Length)
        {
            if (state == State.Ground)
            {
                // Keep the ordinary ASCII path as one write rather than one
                // decoder call or allocation per printable character.
                int end = data[index..].IndexOfAnyExceptInRange((byte)0x20, (byte)0x7e);
                index = end < 0 ? data.Length : index + end;
                if (index == data.Length) break;
            }

            int code, used;
            if (data[index] < 0x80) { code = data[index]; used = 1; }
            else
            {
                if (Rune.DecodeFromUtf8(data[index..], out var rune, out used) == OperationStatus.NeedMoreData)
                {
                    pendingSent = state is not (State.DiscardEscape or State.DiscardCsi or State.DiscardDcs);
                    // Let the real parser see incomplete normal UTF-8 immediately,
                    // too. A following invalid prefix may already emit U+FFFD in
                    // this call even while that next prefix remains incomplete.
                    int end = pendingSent ? data.Length : index;
                    if (end > start) write(data[start..end]);
                    Stash(data[index..]);
                    return;
                }
                code = rune.Value;
            }
            var output = Step(code);
            if (output != Output.Pass)
            {
                if (index > start) write(data[start..index]);
                if (output == Output.Cancel) write("\u0018"u8);
                start = index + used;
            }
            index += used;
        }
        if (start < data.Length) write(data[start..]);
    }

    private void Stash(ReadOnlySpan<byte> bytes)
    {
        bytes.CopyTo(pending);
        pendingCount = bytes.Length;
    }

    private static void Emit(WriteBytes write, Output output, ReadOnlySpan<byte> bytes)
    {
        if (output == Output.Pass) write(bytes);
        else if (output == Output.Cancel) write("\u0018"u8);
    }

    private void Header(State next)
    {
        state = next;
        headerCharacters = collectedCharacters = subParameters = 0;
        parameters = next is State.CsiEntry or State.DcsEntry ? 1 : 0;
    }

    private Output Overflow()
    {
        // CAN abandons the prefix already forwarded to the real parser. Do not
        // forward the rest or its final: a truncated command must never execute.
        state = state switch
        {
            State.Escape or State.EscapeIntermediate => State.DiscardEscape,
            State.DcsEntry or State.DcsParam or State.DcsIntermediate => State.DiscardDcs,
            _ => State.DiscardCsi
        };
        return Output.Cancel;
    }

    private static bool Control(int code) => code < 0x20 || code is >= 0x80 and < 0xa0;

    private Output Step(int code)
    {
        // ESC starts a new sequence from every parser state, including strings.
        if (code == 0x1b) { Header(State.Escape); return Output.Pass; }
        if (state is State.DiscardEscape or State.DiscardCsi or State.DiscardDcs)
        {
            if (code is 0x18 or 0x1a) { state = State.Ground; return Output.Pass; }
            if (state == State.DiscardDcs)
            {
                if (code == 0x9c) state = State.Ground;
                return Output.Drop; // Includes the entire DCS payload through ST.
            }
            if (Control(code)) return Output.Pass;
            if (code >= (state == State.DiscardEscape ? 0x30 : 0x40) && code < 0x7f)
                state = State.Ground;
            return Output.Drop;
        }

        // The pinned parser ignores CAN/SUB inside SOS/PM, but they abandon all
        // its other states. UTF-8 encoded C1 controls must follow that same grammar.
        if (code is 0x18 or 0x1a)
        {
            if (state != State.SosPm) state = State.Ground;
            return Output.Pass;
        }
        if (state == State.Osc)
        {
            if (code is 0x07 or 0x9c) state = State.Ground;
            return Output.Pass;
        }
        if (state is State.DcsPayload or State.ApcPayload or State.SosPm or State.DcsIgnore)
        {
            if (code == 0x9c) state = State.Ground;
            return Output.Pass;
        }
        bool dcs = state is State.DcsEntry or State.DcsParam or State.DcsIntermediate;
        if (dcs && code == 0x9c) { state = State.Ground; return Output.Pass; }
        if (Control(code) || dcs && code == 0x7f) return Output.Pass;
        if (state is not (State.Ground or State.CsiIgnore) && ++headerCharacters > MaxHeaderCharacters)
            return Overflow();

        switch (state)
        {
            case State.Ground:
                break;
            case State.Escape:
                switch (code)
                {
                    case '[': Header(State.CsiEntry); break;
                    case 'P': Header(State.DcsEntry); break;
                    case ']': state = State.Osc; break;
                    case '_': state = State.ApcPayload; break;
                    case '^' or 'X': state = State.SosPm; break;
                    case >= 0x20 and < 0x30:
                        state = State.EscapeIntermediate;
                        return Collect();
                    default: state = State.Ground; break;
                }
                break;
            case State.EscapeIntermediate:
                if (code is >= 0x20 and < 0x30) return Collect();
                if (code is >= 0x30 and < 0x7f) state = State.Ground;
                break;
            case State.CsiEntry:
                if (code is >= 0x3c and <= 0x3f) return Collect();
                if (code is >= 0x30 and < 0x3c) { state = State.CsiParam; return Parameter(code); }
                if (code is >= 0x20 and < 0x30) { state = State.CsiIntermediate; return Collect(); }
                if (code is >= 0x40 and < 0x7f) state = State.Ground;
                break;
            case State.CsiParam:
                if (code is >= 0x30 and < 0x3c) return Parameter(code);
                if (code is >= 0x3c and <= 0x3f) state = State.CsiIgnore;
                else if (code is >= 0x20 and < 0x30) { state = State.CsiIntermediate; return Collect(); }
                else if (code is >= 0x40 and < 0x7f) state = State.Ground;
                break;
            case State.CsiIntermediate:
                if (code is >= 0x20 and < 0x30) return Collect();
                if (code is >= 0x40 and < 0x7f) state = State.Ground;
                break;
            case State.CsiIgnore:
                if (code is >= 0x40 and < 0x7f) state = State.Ground;
                break;
            case State.DcsEntry:
                if (code is >= 0x3c and <= 0x3f) { state = State.DcsParam; return Collect(); }
                if (code is >= 0x30 and < 0x3c)
                {
                    state = code == ':' ? State.DcsIgnore : State.DcsParam;
                    if (state == State.DcsParam) return Parameter(code);
                }
                else if (code is >= 0x20 and < 0x30) { state = State.DcsIntermediate; return Collect(); }
                else if (code is >= 0x40 and < 0x7f) state = State.DcsPayload;
                break;
            case State.DcsParam:
                if (code == ':' || code is >= 0x3c and <= 0x3f) state = State.DcsIgnore;
                else if (code is >= 0x30 and < 0x3c) return Parameter(code);
                else if (code is >= 0x20 and < 0x30) { state = State.DcsIntermediate; return Collect(); }
                else if (code is >= 0x40 and < 0x7f) state = State.DcsPayload;
                break;
            case State.DcsIntermediate:
                if (code is >= 0x20 and < 0x30) return Collect();
                if (code is >= 0x30 and < 0x40) state = State.DcsIgnore;
                else if (code is >= 0x40 and < 0x7f) state = State.DcsPayload;
                break;
        }
        return Output.Pass;
    }

    private Output Collect() => ++collectedCharacters > MaxCollectedCharacters ? Overflow() : Output.Pass;

    private Output Parameter(int code)
    {
        if (code == ';' && ++parameters > MaxParameters) return Overflow();
        // Reserve a subparameter at its colon, before the parser flushes it at
        // another separator or final. This also bounds a trailing empty value.
        if (code == ':' && ++subParameters > MaxSubParameters) return Overflow();
        return Output.Pass;
    }
}
