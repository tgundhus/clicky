using System;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;

namespace Clicky;

// "What is 12 times 8?" is answered at once. "Calculate 12 times 8" also keys the sum into Windows
// Calculator through its own buttons and reads the result back from its display.
internal static class Sum
{
    internal sealed record Request(decimal Left, char Operator, decimal Right, decimal Result, bool UseCalculator)
    {
        internal string Keys => Plain(Left) + Operator + Plain(Right) + "=";
        internal string Describe() => $"{Plain(Left)} {Operator switch { '*' => '×', '/' => '÷', '-' => '−', _ => '+' }} {Plain(Right)}";
        internal string Answer => Plain(Math.Round(Result, 10));
    }

    internal static string Plain(decimal value)
    {
        string text = value.ToString("0.##########", CultureInfo.InvariantCulture);
        return text == "-0" ? "0" : text;
    }

    private const RegexOptions Loose = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string Number = @"(?:\d{1,12}(?:[.,]\d{1,6})?|zero|one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve|twenty|fifty|hundred|null|en|to|tre|fire|fem|seks|sju|syv|åtte|ni|ti|elleve|tolv|tjue|femti|hundre)";
    private const string Lead =
        @"^(?:(?:can|could|would|will) you |kan du )?(?:please |vennligst )?" +
        @"(?<calc>(?:open|start|use|bruk|åpne) (?:the |windows )?(?:calculator|kalkulatoren|kalkulator) (?:and|to|og|til å) (?:calculate |compute |work out |regne ut |regn ut )?|" +
        @"(?:calculate|compute|work out|regn ut|beregn|kalkuler) |" +
        @"(?:in|on|with|i|på|med) (?:the |windows )?(?:calculator|kalkulatoren|kalkulator),? (?:what is |what's |calculate |hva er |regn ut )?)?" +
        @"(?<ask>what is |what's |whats |how much is |how many is |hva er |hva blir |hvor mye er )?";
    private static readonly Regex Infix = new(Lead +
        @"(?<left>" + Number + @") ?(?<operator>plus|\+|pluss|minus|-|−|times|multiplied by|x|\*|×|ganger|gange|divided by|over|/|÷|delt på|dividert med) ?(?<right>" + Number + @")$", Loose);
    private static readonly Regex Prefix = new(Lead +
        @"(?<verb>add|sum|subtract|multiply|divide|legg sammen|trekk|gang|del) (?<left>" + Number + @") (?<join>and|to|plus|from|by|with|og|fra|med|på) (?<right>" + Number + @")$", Loose);
    private static readonly Regex Percent = new(Lead +
        @"(?<left>" + Number + @") ?(?:%|percent|per cent|prosent) (?:of|av) (?<right>" + Number + @")$", Loose);

    internal static Request? Parse(string text)
    {
        string spoken = text.Trim().TrimEnd('?', '.', '!', ' ').Trim('"', '“', '”');
        if (spoken.Length is < 3 or > 120) return null;
        Match match;
        decimal? left, right;
        char operation;
        if ((match = Percent.Match(spoken)).Success)
        {
            // 15 percent of 200 is keyed as 200 × 0.15.
            left = Value(match.Groups["right"].Value);
            right = Value(match.Groups["left"].Value) / 100;
            operation = '*';
        }
        else if ((match = Infix.Match(spoken)).Success)
        {
            left = Value(match.Groups["left"].Value);
            right = Value(match.Groups["right"].Value);
            operation = match.Groups["operator"].Value.ToLowerInvariant() switch
            {
                "plus" or "+" or "pluss" => '+', "minus" or "-" or "−" => '-',
                "divided by" or "over" or "/" or "÷" or "delt på" or "dividert med" => '/', _ => '*'
            };
        }
        else if ((match = Prefix.Match(spoken)).Success)
        {
            left = Value(match.Groups["left"].Value);
            right = Value(match.Groups["right"].Value);
            operation = match.Groups["verb"].Value.ToLowerInvariant() switch
            {
                "add" or "sum" or "legg sammen" => '+', "subtract" or "trekk" => '-', "divide" or "del" => '/', _ => '*'
            };
            // "Subtract 5 from 20" is 20 − 5.
            if (operation == '-' && match.Groups["join"].Value.ToLowerInvariant() is "from" or "fra") (left, right) = (right, left);
        }
        else return null;
        if (left is not { } first || right is not { } second || operation == '/' && second == 0) return null;
        // A bare "2 - 1" with no question or calculator word is more likely a score or a range than a sum.
        bool calculator = match.Groups["calc"].Success, asked = match.Groups["ask"].Success;
        if (!calculator && !asked && Regex.IsMatch(spoken, @"^[\d.,]+ ?[-/x] ?[\d.,]+$", Loose)) return null;
        decimal result;
        try { result = operation switch { '+' => first + second, '-' => first - second, '/' => first / second, _ => first * second }; }
        catch (OverflowException) { return null; }
        return new(first, operation, second, result, calculator);
    }

    private static decimal? Value(string word) => word.ToLowerInvariant() switch
    {
        "zero" or "null" => 0, "one" or "en" => 1, "two" or "to" => 2, "three" or "tre" => 3, "four" or "fire" => 4,
        "five" or "fem" => 5, "six" or "seks" => 6, "seven" or "sju" or "syv" => 7, "eight" or "åtte" => 8, "nine" or "ni" => 9,
        "ten" or "ti" => 10, "eleven" or "elleve" => 11, "twelve" or "tolv" => 12, "twenty" or "tjue" => 20,
        "fifty" or "femti" => 50, "hundred" or "hundre" => 100,
        _ => decimal.TryParse(word.Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal value) ? value : null
    };

    // Calculator's display reads "Display is 96" in the user's language and number format.
    internal static bool Shows(string display, decimal expected)
    {
        string digits = Regex.Replace(display, @"\D", "");
        string wanted = Regex.Replace(Plain(Math.Abs(expected)), @"\D", "");
        // A long fraction is rounded differently by Calculator, so its first nine digits decide.
        return digits.Length > 0 && (digits == wanted ||
            digits.Length >= 9 && wanted.Length >= 9 && string.CompareOrdinal(digits, 0, wanted, 0, 9) == 0);
    }

    internal static string ReadDisplay(IntPtr window)
    {
        var display = AutomationElement.FromHandle(window).FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, "CalculatorResults"));
        return display?.Current.Name ?? "";
    }
}

public partial class Companion
{
    private async Task<bool> TrySumAsync(string text, Destination target, CancellationToken token)
    {
        if (Sum.Parse(text) is not { } sum) return false;
        ClearConversation();
        string answer = $"{sum.Describe()} = {sum.Answer}";
        if (!sum.UseCalculator)
        {
            Note(answer);
            return true;
        }
        var plan = WorkflowPlan.Parse("open Calculator", target, apps, preferences, nameMemory.Entries)
            ?? throw new InvalidOperationException("I couldn’t find Calculator.");
        await Executor.Shared.PrepareSwitchAsync(token);
        var surface = new WorkflowSurface(timings, PreviewStep, default);
        await surface.RestoreAsync(target, handle, token);
        var opened = await new WorkflowRunner(surface, norwegian: requestLanguage == "no", timings: timings)
            .RunAsync(plan, target, (_, _) => { }, token);
        token.ThrowIfCancellationRequested();
        if (opened.Failure is { } problem)
        {
            Note($"{answer}\n{problem}");
            return true;
        }
        destination = opened.Target;
        Hide();
        await Executor.Shared.CalculateAsync(opened.Target, sum.Keys, token);
        string display = "";
        for (int attempt = 0; attempt < 12 && !Sum.Shows(display, sum.Result); attempt++)
        {
            if (attempt > 0) await Task.Delay(40, token);
            display = await Desktop.ReadAsync(opened.Target.Window, _ => Sum.ReadDisplay(opened.Target.Window), token);
        }
        if (Sum.Shows(display, sum.Result)) Done(answer);
        else Note($"{answer}\n" + (requestLanguage == "no" ? "Kalkulator viser noe annet. Sjekk den." : "Calculator shows something else. Check it."));
        return true;
    }
}
