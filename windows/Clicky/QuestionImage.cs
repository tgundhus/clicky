using System;
using System.Linq;

namespace Clicky;

// A single, freshly captured frame. Never part of ChatTurn, preferences or a session report.
internal sealed record QuestionImage(byte[] Jpeg, string Metadata)
{
    internal const int MaxBytes = 2 * 1024 * 1024;
    internal const int MaxMetadata = 512;

    internal void Validate()
    {
        if (Jpeg is not { Length: >= 4 and <= MaxBytes } || Jpeg[0] != 0xff || Jpeg[1] != 0xd8 || Jpeg[2] != 0xff ||
            Jpeg[^2] != 0xff || Jpeg[^1] != 0xd9 || string.IsNullOrWhiteSpace(Metadata) ||
            Metadata.Length > MaxMetadata || Metadata.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029'))
            throw new InvalidOperationException("The window image is invalid. Ask again with the app in front.");
    }
}
