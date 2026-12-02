using System;
using System.Text;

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
/// It also keeps the FIELD the keyboard believes in: the recent text that was delivered.
/// The keyboard keeps its own memory of what was typed and acts on it (it re-opens the
/// last word, it predicts from the text before the cursor). When this class answered
/// "the field is empty" after every word, SwiftKey treated each space as the start of a
/// sentence and inserted its top suggestion "I" (9 times in one trace), and a re-opened
/// word such as "oous-5" was not recognised as "oous-" plus a new "5", so the 5 was lost.
///
/// ONE instance must live as long as the terminal view. Android re-creates the input
/// connection several times a minute; an instance per connection forgets everything at
/// each of those moments.
///
/// It has no Android types on purpose, so recorded keyboard traces can be replayed on a
/// desktop: tools/tests/ImeReplay.
/// </summary>
public sealed class ImeTextReconciler
{
    private const char BackspaceChar = '\x7f';
    private const string Backspace = "\x7f";
    private const int DeliveredLimit = 256;

    private readonly Action<string> _send;

    // The printable text that reached the shell, newest last, with backspaces applied.
    // This is the field as the keyboard should see it. Enter is not recorded here: the
    // keyboard is not told about a raw Enter either and keeps the old word in its memory.
    private readonly StringBuilder _delivered = new();

    // The keyboard's current word as we last saw it. While a composing region is open it
    // is the live word; after a commit it is the text that was committed.
    private string _record = "";

    // Leading characters of _record that were ADOPTED, not sent: the keyboard restored a
    // region we never typed here (a word from another app).
    private int _adoptedLength;

    // No composing region is open right now.
    private bool _regionClosed;

    // _record was written by commitText, so everything in it has been delivered and is
    // finished business. A following commit is therefore NEW text.
    private bool _recordIsCommitted;

    public ImeTextReconciler(Action<string> send)
    {
        _send = send ?? throw new ArgumentNullException(nameof(send));
    }

    /// <summary>
    /// The text before the cursor, as the keyboard should be told: what was delivered,
    /// plus any word it restored that we are still holding back.
    /// </summary>
    public string FieldText
    {
        get
        {
            if (_regionClosed || _adoptedLength == 0) return _delivered.ToString();
            int sentPartOfRecord = Math.Min(_record.Length - _adoptedLength, _delivered.Length);
            return _delivered.ToString(0, _delivered.Length - sentPartOfRecord) + _record;
        }
    }

    /// <summary>State in one line, for traces.</summary>
    public string Describe()
    {
        string field = _delivered.Length > 16 ? _delivered.ToString(_delivered.Length - 16, 16) : _delivered.ToString();
        return $"record=[{_record}] adopted={_adoptedLength} closed={_regionClosed} committed={_recordIsCommitted} field=[{field}]";
    }

    /// <summary>Android created a new input connection: any open word is finished.</summary>
    public void ConnectionRestarted()
    {
        _regionClosed = true;
    }

    public void SetComposingText(string text)
    {
        text ??= "";

        if (_regionClosed)
        {
            _regionClosed = false;
            // The keyboard may open the new region over text that was ALREADY delivered,
            // because its own memory still holds it: after "ls"+Enter, typing "m" arrives
            // as "lsm"; after "oous-", typing "5" arrives as "oous-5".
            _record = AlreadyDeliveredWordFor(text);
            _adoptedLength = 0;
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
            Deliver(text);
        }
        else if (_regionClosed)
        {
            // The region was composed live, then closed, and now the keyboard finalises.
            // The shell may already have acted on the echoed bytes, so never erase here.
            if (text == _record)
            {
                // Same word again (Samsung: finishComposingText, then commitText(word)).
            }
            else if (_record.Length > 0 && text.StartsWith(_record, StringComparison.Ordinal))
            {
                Deliver(text.Substring(_record.Length));
            }
            else
            {
                Deliver(text);
            }
        }
        else if (_adoptedLength > 0 && _adoptedLength == _record.Length &&
                 text.StartsWith(_record, StringComparison.Ordinal))
        {
            // A fully held word that the keyboard now finalises: it was real input.
            Deliver(text);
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
    /// The keyboard turns existing field text into its composing region (it does this to
    /// edit the last word again). Offsets count from the start of <see cref="FieldText"/>.
    /// Only a region that ends at the cursor can be honoured: a terminal cannot edit in
    /// the middle of what was sent.
    /// </summary>
    public void SetComposingRegion(int start, int end)
    {
        if (start > end) (start, end) = (end, start);
        string field = FieldText;
        start = Math.Max(0, Math.Min(start, field.Length));
        end = Math.Max(0, Math.Min(end, field.Length));

        if (start == end)
        {
            _regionClosed = true;
            return;
        }
        if (end != field.Length) return;

        _record = field.Substring(start);
        _adoptedLength = 0;
        _regionClosed = false;
        _recordIsCommitted = false;
    }

    /// <summary>
    /// The keyboard deletes characters before the cursor. Sends one backspace per
    /// character unless a composing region is open (there the keyboard reports the
    /// deletion as a shorter composing text, and that path sends the erase).
    /// </summary>
    public void DeleteSurroundingText(int beforeLength)
    {
        if (beforeLength <= 0) return;

        bool regionOpen = !_regionClosed && _record.Length > 0;
        if (regionOpen) return;

        for (int index = 0; index < beforeLength; index++)
            Deliver(Backspace);

        // What was delivered is no longer what the record says.
        _record = "";
        _adoptedLength = 0;
    }

    /// <summary>The backspace KEY (a raw key event, not a field edit) was pressed.</summary>
    public void BackspaceKey()
    {
        Deliver(Backspace);
        if (_record.Length > _adoptedLength)
            _record = _record.Substring(0, _record.Length - 1);
        else
        {
            _record = "";
            _adoptedLength = 0;
        }
    }

    /// <summary>A raw Enter or Tab arrived: whatever word was open is finished.</summary>
    public void NoteLineKey()
    {
        if (_record.Length > 0) _regionClosed = true;
    }

    /// <summary>
    /// If <paramref name="text"/> is the last delivered word with exactly one change at
    /// its end -- one character added, or one removed -- return that delivered word, so
    /// only the change is sent. Otherwise return "" and the text counts as new.
    ///
    /// Deliberately narrow. A one-character text is always new (typing "l" after "al"
    /// must not vanish). A word that merely equals the last delivered word is new too
    /// (swiping "ls" twice must give two). A swipe adds many characters, never one.
    /// </summary>
    private string AlreadyDeliveredWordFor(string text)
    {
        if (text.Length < 2) return "";

        string grownFrom = text.Substring(0, text.Length - 1);
        if (DeliveredEndsWithWord(grownFrom)) return grownFrom;

        int shrunkFromLength = text.Length + 1;
        if (_delivered.Length >= shrunkFromLength)
        {
            string shrunkFrom = _delivered.ToString(_delivered.Length - shrunkFromLength, shrunkFromLength);
            // A word does not end in a space: "ls" arriving after "ls " is the next word.
            if (!char.IsWhiteSpace(shrunkFrom[shrunkFrom.Length - 1]) &&
                shrunkFrom.StartsWith(text, StringComparison.Ordinal) && DeliveredEndsWithWord(shrunkFrom))
                return shrunkFrom;
        }
        return "";
    }

    /// <summary>The delivered text ends with <paramref name="word"/>, and it starts there.</summary>
    private bool DeliveredEndsWithWord(string word)
    {
        if (word.Length == 0 || word.Length > _delivered.Length) return false;
        int start = _delivered.Length - word.Length;
        for (int index = 0; index < word.Length; index++)
            if (_delivered[start + index] != word[index]) return false;
        return start == 0 || !char.IsLetterOrDigit(_delivered[start - 1]);
    }

    /// <summary>Send to the shell and keep the field in step with it.</summary>
    private void Deliver(string text)
    {
        if (text.Length == 0) return;
        _send(text);
        foreach (char character in text)
        {
            if (character == BackspaceChar)
            {
                if (_delivered.Length > 0) _delivered.Length--;
            }
            else if (character >= ' ')
            {
                _delivered.Append(character);
            }
        }
        if (_delivered.Length > DeliveredLimit)
            _delivered.Remove(0, _delivered.Length - DeliveredLimit);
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
            Deliver(Backspace);

        if (next.Length > commonLength)
            Deliver(next.Substring(commonLength));

        _adoptedLength = Math.Min(_adoptedLength, commonLength);
    }
}
