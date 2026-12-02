using System;

namespace SmartTerminal.Input;

/// <summary>
/// Turns what a soft keyboard tells an Android input connection into the bytes a
/// terminal should receive.
///
/// A keyboard edits a text FIELD (set the word being composed, replace it, commit it).
/// A terminal has no field: once a byte is sent, the shell may already have acted on it.
/// This class owns the one rule that bridges the two: EVERY CHARACTER THE USER ENTERED IS
/// SENT EXACTLY ONCE -- never dropped, never doubled -- whichever of its dialects the
/// keyboard speaks:
///
///   composing dialect  setComposingText("l"), ("ls"), then commitText("ls")
///   commit dialect     commitText("l"), commitText("s")        (SwiftKey, seen 2026-12-02)
///   whole-word         setComposingText("hello"), commitText("hello ")   (swipe)
///
/// It has no Android types on purpose, so recorded keyboard traces can be replayed on a
/// desktop: tools/tests/ImeReplay. Before 2026-12-02 this logic lived inside the Android
/// input connection and its replay corpus was never committed; the commit dialect then
/// lost every letter but the first, and nothing could show it short of typing on a phone.
/// </summary>
public sealed class ImeTextReconciler
{
    private const string Backspace = "\x7f";

    private readonly Action<string> _send;

    // The keyboard's current word as we last saw it. Its meaning depends on the two flags:
    // while a composing region is open it is the live word; after a commit it is the text
    // that was committed (kept only so a re-opened region carrying it can be recognised).
    private string _record = "";

    // Leading characters of _record that were ADOPTED, not sent: the keyboard restored a
    // region we never typed here (a word from another app, or an earlier word in this one).
    private int _adoptedLength;

    // No composing region is open right now.
    private bool _regionClosed;

    // _record was written by commitText, so everything in it has been delivered and is
    // finished business. A following commit is therefore NEW text. Without this flag a
    // second commit was mistaken for "the keyboard re-committing the word I just echoed"
    // and dropped -- the 2026-12-02 failure.
    private bool _recordIsCommitted;

    public ImeTextReconciler(Action<string> send)
    {
        _send = send ?? throw new ArgumentNullException(nameof(send));
    }

    /// <summary>State in one line, for traces.</summary>
    /// <summary>
    /// What the keyboard should be told our field holds: the word being composed right
    /// now, or nothing. Committed text has gone to the shell and is no longer ours to
    /// edit, so the field counts as empty again after every commit.
    /// </summary>
    public string FieldText => _regionClosed ? "" : _record;

    public string Describe() =>
        $"record=[{_record}] adopted={_adoptedLength} closed={_regionClosed} committed={_recordIsCommitted}";

    public void SetComposingText(string text)
    {
        text ??= "";

        if (_regionClosed)
        {
            _regionClosed = false;
            // The keyboard keeps its own model of the field, so a new word may re-open the
            // region with the PREVIOUS word still in front: after "ls"+Enter, typing "moc"
            // arrives as "lsm", "lsmo", "lsmoc". If the region starts with what was already
            // delivered, keep that as the baseline and send only the tail.
            if (_record.Length == 0 || !text.StartsWith(_record, StringComparison.Ordinal))
            {
                _record = "";
                _adoptedLength = 0;
            }
        }
        _recordIsCommitted = false;

        // Nothing on record and a whole word arrives at once: it was not typed letter by
        // letter here. Hold it; a commit releases it if it was real input (swipe).
        if (_record.Length == 0 && text.Length > 1)
        {
            _record = text;
            _adoptedLength = text.Length;
            return;
        }

        SendDifference(text);
    }

    public void CommitText(string text)
    {
        text ??= "";

        if (_regionClosed && _recordIsCommitted)
        {
            // Commit after commit: plain new text (the commit dialect, one letter each).
            Send(text);
        }
        else if (_regionClosed)
        {
            // The region was composed live, then closed, and now the keyboard finalises.
            // The shell may already have acted on the echoed bytes, so never erase here.
            if (text == _record)
            {
                // Same word again (Samsung: finishComposingText, then commitText(word)).
            }
            else if (text.StartsWith(_record, StringComparison.Ordinal))
            {
                Send(text.Substring(_record.Length));
            }
            else
            {
                Send(text);
            }
        }
        else if (_adoptedLength > 0 && _adoptedLength == _record.Length &&
                 text.StartsWith(_record, StringComparison.Ordinal))
        {
            // A fully held word that the keyboard now finalises: it was real input.
            Send(text);
        }
        else
        {
            SendDifference(text);
        }

        _record = text;
        _adoptedLength = 0;
        _regionClosed = true;
        _recordIsCommitted = true;
    }

    /// <summary>The keyboard ended the composition. Everything typed was already sent.</summary>
    public void FinishComposingText()
    {
        _regionClosed = true;
    }

    /// <summary>
    /// The keyboard deletes characters before the cursor. Returns nothing; sends one
    /// backspace per character unless a composing region is open (there the keyboard
    /// reports the deletion as a shorter composing text, and that path sends the erase).
    /// </summary>
    public void DeleteSurroundingText(int beforeLength)
    {
        if (beforeLength <= 0) return;

        bool regionOpen = !_regionClosed && _record.Length > 0;
        if (regionOpen) return;

        for (int index = 0; index < beforeLength; index++)
            _send(Backspace);

        // What was delivered is no longer what the record says.
        _record = "";
        _adoptedLength = 0;
    }

    /// <summary>A raw Enter or Tab arrived: whatever word was open is finished.</summary>
    public void NoteLineKey()
    {
        if (_record.Length > 0) _regionClosed = true;
    }

    private void Send(string text)
    {
        if (text.Length > 0) _send(text);
    }

    /// <summary>
    /// Send only what changed between the recorded word and the new one: backspaces for
    /// the part the keyboard revised away, then the characters that replaced it.
    /// </summary>
    private void SendDifference(string next)
    {
        string previous = _record;
        _record = next;
        if (previous == next) return;

        int commonLength = 0;
        while (commonLength < previous.Length && commonLength < next.Length &&
               previous[commonLength] == next[commonLength])
            commonLength++;

        // Never backspace over adopted characters: they were never sent, so an erase
        // there would eat real terminal content.
        int eraseFrom = Math.Max(commonLength, _adoptedLength);
        for (int index = eraseFrom; index < previous.Length; index++)
            _send(Backspace);

        if (next.Length > commonLength)
            _send(next.Substring(commonLength));

        _adoptedLength = Math.Min(_adoptedLength, commonLength);
    }
}
