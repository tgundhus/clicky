//
//  SpokenInput.swift
//  leanring-buddy
//
//  Sorts what the user said before anything runs: an aside is dropped,
//  several commands said in one breath are split, and the rest is either
//  a command the Mac can carry out itself or a question for Claude.
//  Everything here is plain text handling with no system calls, so it is
//  covered by unit tests.
//

import Foundation

enum SpokenInputKind: Equatable {
    /// Thinking aloud ("hmm", "okay"). Nothing runs.
    case aside
    /// "Stop", "cancel". Ends whatever is running.
    case stop
    /// A whole short yes or no.
    case answer
    /// A question for the assistant.
    case question
    /// Text the user wants written somewhere.
    case dictation
    /// Something to do on the computer.
    case command
}

enum SpokenInput {

    private static let commandStarterPattern =
        "(?:open|start|launch|run|close|quit|hide|minimi[sz]e|maximi[sz]e|restore|switch|go|check|show|find|search|look|write|type|paste|click|press|"
        + "send|tell|read|scroll|play|pause|stop|create|make|turn|enable|disable|select|choose|copy|save|what|who|where|when|why|how|which|"
        + "åpne|lukk|skjul|minimer|maksimer|bytt|gå|sjekk|vis|finn|søk|skriv|lim|klikk|trykk|les|rull|spill|lag|velg|kopier|lagre|slå|"
        + "hva|hvem|hvor|hvordan|hvorfor|når)\\b"

    /// A connector between two commands. It only counts where the words after
    /// it start a new command, so "search for cats and dogs" stays whole.
    private static let commandBoundaryExpression = makeExpression(
        "(?:,? (?:and then|and also|and after that|then|and|og så|og deretter|og etterpå|deretter|og)|,|;|\\.) +(?:(?:also|then|please|så|også) +)?(?="
            + commandStarterPattern + ")"
    )

    private static let commandOpeningExpression = makeExpression(
        "^(?:(?:can|could|would|will) you |kan du |please |vennligst |first,? |først,? )*" + commandStarterPattern
    )

    private static let asideExpression = makeExpression(
        "^(?:hmm+|uh+|um+|eh+|ok(?:ay)?|right|well|so|let me think|let's see|one moment|hold on|vent litt|la meg tenke|øh+|ehm+)[.!? ]*$"
    )

    private static let stopExpression = makeExpression(
        "^(?:please )?(?:stop|cancel|never mind|nevermind|forget it|abort|stopp|avbryt|glem det)(?: it| that| now| please)?[.!? ]*$"
    )

    private static let yesExpression = makeExpression(
        "^(?:yes|yeah|yep|yup|sure|ok(?:ay)?|do it|go ahead|send it|confirm|correct|ja|jepp|jada|gjør det|send den|bekreft)(?: please| thanks| takk)?[.!? ]*$"
    )

    private static let noExpression = makeExpression(
        "^(?:no|nope|nah|don't|do not|cancel|nei|ikke|avbryt)(?: thanks| thank you| takk)?[.!? ]*$"
    )

    private static let questionExpression = makeExpression(
        "^(?:what|why|who|whose|how|when|where|which|is|are|does|do|did|can|could|should|explain|tell me|hva|hvem|hvorfor|hvordan|når|hvor|forklar)\\b"
    )

    private static let dictationExpression = makeExpression(
        "^(?:(?:can|could|would|will) you |kan du )?(?:please |vennligst )?(?:write|type|paste|add|skriv|lim inn|legg til)\\b"
    )

    /// True for a whole short "yes", false for a whole short "no", nil for anything else.
    static func yesOrNoAnswer(in spokenText: String) -> Bool? {
        let trimmedText = spokenText.trimmingCharacters(in: .whitespacesAndNewlines)
        guard trimmedText.count <= 40 else { return nil }
        if matches(yesExpression, trimmedText) { return true }
        if matches(noExpression, trimmedText) { return false }
        return nil
    }

    static func classify(_ spokenText: String) -> SpokenInputKind {
        let trimmedText = spokenText.trimmingCharacters(in: .whitespacesAndNewlines)
        if trimmedText.isEmpty || matches(asideExpression, trimmedText) { return .aside }
        if matches(stopExpression, trimmedText) { return .stop }
        if yesOrNoAnswer(in: trimmedText) != nil { return .answer }
        if matches(dictationExpression, trimmedText) { return .dictation }
        if trimmedText.hasSuffix("?") || matches(questionExpression, trimmedText) { return .question }
        return .command
    }

    /// "Hide Notes and open the calculator" is two commands in one breath.
    /// Returns the sentence unchanged, as one piece, when it is not clearly
    /// several commands.
    static func splitIntoCommands(_ spokenText: String) -> [String] {
        let trimmedText = spokenText.trimmingCharacters(in: .whitespacesAndNewlines)
        guard trimmedText.count >= 8, trimmedText.count <= 400, matches(commandOpeningExpression, trimmedText) else {
            return [trimmedText]
        }

        let textAsNSString = trimmedText as NSString
        let boundaryMatches = commandBoundaryExpression.matches(
            in: trimmedText,
            range: NSRange(location: 0, length: textAsNSString.length)
        )

        // Each cut is where one command ends and where the next one starts.
        var cuts: [(endOfCommand: Int, startOfNextCommand: Int)] = []
        var startOfCurrentCommand = 0
        for boundaryMatch in boundaryMatches {
            let boundaryRange = boundaryMatch.range
            let commandBeforeBoundary = textAsNSString.substring(
                with: NSRange(location: startOfCurrentCommand, length: boundaryRange.location - startOfCurrentCommand)
            )
            // One word is not a command of its own ("open, then ...").
            if wordCount(in: commandBeforeBoundary) < 2 { continue }
            cuts.append((endOfCommand: boundaryRange.location, startOfNextCommand: boundaryRange.location + boundaryRange.length))
            startOfCurrentCommand = boundaryRange.location + boundaryRange.length
        }

        if let lastCut = cuts.last {
            let lastCommand = textAsNSString.substring(from: lastCut.startOfNextCommand)
                .trimmingCharacters(in: CharacterSet(charactersIn: ".!? "))
            if wordCount(in: lastCommand) < 2 { cuts.removeLast() }
        }

        guard !cuts.isEmpty, cuts.count <= 5 else { return [trimmedText] }

        var commands: [String] = []
        startOfCurrentCommand = 0
        for cut in cuts {
            let command = textAsNSString.substring(
                with: NSRange(location: startOfCurrentCommand, length: cut.endOfCommand - startOfCurrentCommand)
            )
            commands.append(command.trimmingCharacters(in: .whitespacesAndNewlines))
            startOfCurrentCommand = cut.startOfNextCommand
        }
        commands.append(textAsNSString.substring(from: startOfCurrentCommand).trimmingCharacters(in: .whitespacesAndNewlines))
        return commands
    }

    private static func wordCount(in text: String) -> Int {
        text.split(whereSeparator: { $0 == " " }).count
    }

    private static func matches(_ expression: NSRegularExpression, _ text: String) -> Bool {
        expression.firstMatch(in: text, range: NSRange(location: 0, length: (text as NSString).length)) != nil
    }

    private static func makeExpression(_ pattern: String) -> NSRegularExpression {
        // The patterns are fixed strings in this file, so a failure here is a
        // programming mistake that the unit tests catch.
        try! NSRegularExpression(pattern: pattern, options: [.caseInsensitive])
    }
}
