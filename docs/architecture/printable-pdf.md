# Selected-message printable PDF source contract

`PrintablePdfComposer` accepts the same plain-text projection used by the
selected-message printable-text action. It creates an in-memory PDF; the caller
is responsible for the existing owner-only, atomic, create-new publication path
and for clearing the returned byte array after saving. This export contains
message text and selected headers, not attachments or a claim of original MIME.
The current Print command prepares a PDF for printing; it does not invoke a
native print dialog or printer.

The composer uses the Inter Regular font already embedded by
`Avalonia.Fonts.Inter` 12.1.1 and pinned SkiaSharp 3.119.4. It accepts only
individual characters from Basic/Extended Latin, Greek, Cyrillic, Latin
Extended Additional, General Punctuation, and Currency Symbols for which the
embedded font has a glyph. It rejects combining marks, bidirectional/complex
scripts, surrogate pairs, controls other than line endings, and missing glyphs
before writing a PDF. This is a bounded Unicode improvement, not a promise to
render every writing system. Users can use UTF-8 text or original-byte EML
where the PDF path cannot preserve their content.

The source limits input to 128 Ki UTF-16 code units, output to 64 pages and
4 MiB, and the layout to 48 lines per page. The two PDF commands first admit
the selected message's source body and headers against that same input budget
without assembling the full printable string. For HTML-only mail the HTML
source length is a conservative bound; an HTML-heavy message may be held even
if safe conversion would shorten it. The hold is explicit and writes no PDF.
UTF-8 text export retains its existing behavior. A completed line is measured before
rendering; an overlong line wraps on admitted character boundaries. Output
stays in a bounded memory stream. The source checks the PDF header and EOF
marker before returning a copy, and clears its working buffer afterward. No
message content is written to diagnostics. Those marker checks are only a
fail-closed guard; final PDF parsing remains an acceptance task.

Final acceptance still requires build/package checks for macOS, Windows,
Android, and iOS; inspecting rendered and extracted text from representative
Latin/Greek/Cyrillic mail and rejection cases; checking page bounds, font
embedding, PDF accessibility/reading order, no-overwrite publication, and
device failure/recovery behavior. Do not count this source slice as a passed
PDF/print certification before those checks.

Inter's copyright and SIL Open Font License 1.1 text are distributed at
`THIRD_PARTY_NOTICES/Inter-OFL.txt` in the desktop, Android, and iOS packages.
