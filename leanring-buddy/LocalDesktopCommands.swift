//
//  LocalDesktopCommands.swift
//  leanring-buddy
//
//  Commands the Mac carries out itself, without asking Claude: open or
//  switch to an app, open a web site, open mail or the calendar, and hide
//  or minimize a window. Anything that does not clearly fit goes to Claude
//  as before.
//
//  Parsing is plain text handling and is unit tested. Carrying a command
//  out uses NSWorkspace, and the Accessibility API for minimizing.
//

import AppKit
import ApplicationServices
import Foundation

/// What the user asked for, read from their words only.
enum LocalDesktopCommand: Equatable {
    case openApplication(named: String)
    case openWebSite(URL)
    case openMail
    case openCalendar
    /// nil means the window in front ("minimize this").
    case minimizeApplication(named: String?)
}

/// A command whose target has been found on this Mac and is ready to run.
enum PreparedLocalDesktopCommand {
    case openApplication(applicationURL: URL, displayName: String)
    case openWebSite(URL)
    case minimizeApplication(NSRunningApplication)
}

struct LocalDesktopCommandError: LocalizedError {
    let spokenReason: String
    var errorDescription: String? { spokenReason }
}

enum LocalDesktopCommands {

    // MARK: - Reading the words

    private static let politeOpeningExpression = makeExpression(
        "^(?:(?:can|could|would|will) you |kan du |please |vennligst |now |and |then |also |nå |og |så )+"
    )

    private static let politeEndingExpression = makeExpression(
        "(?: please| for me| now| thanks| thank you| takk| for meg| nå)+$"
    )

    private static let openExpression = makeExpression(
        "^(?:open up|open|start|launch|run|switch to|switch over to|go to|bring up|show me|show|check|åpne|start|bytt til|gå til|vis meg|vis|sjekk) (?:the |my |up |min |mitt |mine )?(.+)$"
    )

    private static let minimizeExpression = makeExpression(
        "^(?:hide|minimi[sz]e|skjul|minimer) (?:the |my |min |mitt )?(.+)$"
    )

    private static let webSiteExpression = makeExpression(
        "^(?:https?://)?((?:[a-z0-9-]+\\.)+[a-z]{2,})(/[^ ]*)?$"
    )

    private static let mailWords: Set<String> = [
        "mail", "email", "e-mail", "emails", "inbox", "mail app", "e-post", "epost", "e-posten", "eposten", "innboks", "innboksen"
    ]

    private static let calendarWords: Set<String> = [
        "calendar", "calendar app", "kalender", "kalenderen", "kalenderen min"
    ]

    private static let frontWindowWords: Set<String> = [
        "this", "it", "that", "this window", "that window", "this app", "the window", "window", "dette", "den", "det", "dette vinduet", "vinduet"
    ]

    /// Names people say that differ from the app's own name.
    private static let bundleIdentifiersBySpokenName: [String: String] = [
        "calculator": "com.apple.calculator",
        "kalkulator": "com.apple.calculator",
        "kalkulatoren": "com.apple.calculator",
        "notes": "com.apple.Notes",
        "notater": "com.apple.Notes",
        "safari": "com.apple.Safari",
        "finder": "com.apple.finder",
        "terminal": "com.apple.Terminal",
        "messages": "com.apple.MobileSMS",
        "meldinger": "com.apple.MobileSMS",
        "music": "com.apple.Music",
        "musikk": "com.apple.Music",
        "photos": "com.apple.Photos",
        "bilder": "com.apple.Photos",
        "reminders": "com.apple.reminders",
        "påminnelser": "com.apple.reminders",
        "maps": "com.apple.Maps",
        "kart": "com.apple.Maps",
        "textedit": "com.apple.TextEdit",
        "text edit": "com.apple.TextEdit",
        "settings": "com.apple.systempreferences",
        "system settings": "com.apple.systempreferences",
        "innstillinger": "com.apple.systempreferences",
        "systeminnstillinger": "com.apple.systempreferences",
        "app store": "com.apple.AppStore",
        "facetime": "com.apple.FaceTime",
        "preview": "com.apple.Preview"
    ]

    /// Reads one spoken command. Returns nil when the words are not clearly
    /// one of the commands above, so the caller can ask Claude instead.
    static func parse(_ spokenCommand: String) -> LocalDesktopCommand? {
        var request = spokenCommand
            .trimmingCharacters(in: .whitespacesAndNewlines)
            .trimmingCharacters(in: CharacterSet(charactersIn: ".!?,;"))
        request = removingMatches(of: politeOpeningExpression, from: request)
        request = removingMatches(of: politeEndingExpression, from: request)
            .trimmingCharacters(in: .whitespacesAndNewlines)
        guard !request.isEmpty, request.count <= 80 else { return nil }

        if let target = firstCapture(of: minimizeExpression, in: request) {
            let normalizedTarget = target.lowercased()
            if frontWindowWords.contains(normalizedTarget) { return .minimizeApplication(named: nil) }
            guard looksLikeApplicationName(target) else { return nil }
            return .minimizeApplication(named: target)
        }

        guard let target = firstCapture(of: openExpression, in: request) else { return nil }
        let normalizedTarget = target.lowercased()

        if mailWords.contains(normalizedTarget) { return .openMail }
        if calendarWords.contains(normalizedTarget) { return .openCalendar }
        if let webSiteURL = webSiteURL(from: normalizedTarget) { return .openWebSite(webSiteURL) }

        // "Check ..." and "show ..." are only commands for mail, the calendar
        // and web sites. "Show me how this works" is a question for Claude.
        let firstWord = request.lowercased().split(separator: " ").first.map(String.init) ?? ""
        if ["check", "show", "sjekk", "vis"].contains(firstWord) { return nil }

        // "notes.txt" is a file, not an app.
        if !normalizedTarget.contains(" ") && normalizedTarget.contains(".") { return nil }

        guard looksLikeApplicationName(target) else { return nil }
        return .openApplication(named: target)
    }

    /// An app name is short and has none of the words that turn the sentence
    /// into a wider request ("open the file I was working on").
    private static func looksLikeApplicationName(_ target: String) -> Bool {
        let words = target.lowercased().split(separator: " ").map(String.init)
        guard !words.isEmpty, words.count <= 3 else { return false }
        let wordsThatAreNotPartOfAName: Set<String> = [
            "and", "or", "in", "on", "at", "with", "from", "that", "which", "i", "you", "file", "folder", "document",
            "tab", "window", "page", "link", "button", "menu", "og", "eller", "på", "med", "fra", "som", "jeg", "du"
        ]
        return !words.contains(where: { wordsThatAreNotPartOfAName.contains($0) })
    }

    private static func webSiteURL(from normalizedTarget: String) -> URL? {
        guard !normalizedTarget.contains(" ") else { return nil }
        let targetAsNSString = normalizedTarget as NSString
        guard let match = webSiteExpression.firstMatch(
            in: normalizedTarget,
            range: NSRange(location: 0, length: targetAsNSString.length)
        ) else { return nil }
        let hostName = targetAsNSString.substring(with: match.range(at: 1))
        let pathRange = match.range(at: 2)
        let path = pathRange.location == NSNotFound ? "" : targetAsNSString.substring(with: pathRange)
        // A file name such as "notes.txt" also has a dot. Only the common
        // endings of web addresses count as a site.
        let fileEndingsThatAreNotSites: Set<String> = ["app", "txt", "pdf", "doc", "docx", "png", "jpg", "zip", "md", "swift"]
        if let lastPart = hostName.split(separator: ".").last, fileEndingsThatAreNotSites.contains(String(lastPart)) { return nil }
        return URL(string: "https://" + hostName + path)
    }

    // MARK: - Finding the target on this Mac

    /// Finds what the command refers to. Returns nil when it cannot be found,
    /// so the sentence goes to Claude instead of failing.
    @MainActor
    static func prepare(_ command: LocalDesktopCommand) -> PreparedLocalDesktopCommand? {
        switch command {
        case .openWebSite(let webSiteURL):
            return .openWebSite(webSiteURL)

        case .openMail:
            let mailApplicationURL = URL(string: "mailto:").flatMap { NSWorkspace.shared.urlForApplication(toOpen: $0) }
                ?? NSWorkspace.shared.urlForApplication(withBundleIdentifier: "com.apple.mail")
            guard let mailApplicationURL else { return nil }
            return .openApplication(applicationURL: mailApplicationURL, displayName: displayName(of: mailApplicationURL))

        case .openCalendar:
            // Outlook holds the calendar when it is the mail app; otherwise use Apple's Calendar.
            if let mailApplicationURL = URL(string: "mailto:").flatMap({ NSWorkspace.shared.urlForApplication(toOpen: $0) }),
               Bundle(url: mailApplicationURL)?.bundleIdentifier == "com.microsoft.Outlook" {
                return .openApplication(applicationURL: mailApplicationURL, displayName: displayName(of: mailApplicationURL))
            }
            guard let calendarApplicationURL = NSWorkspace.shared.urlForApplication(withBundleIdentifier: "com.apple.iCal") else {
                return nil
            }
            return .openApplication(applicationURL: calendarApplicationURL, displayName: "Calendar")

        case .openApplication(let spokenName):
            guard let applicationURL = applicationURL(forSpokenName: spokenName) else { return nil }
            return .openApplication(applicationURL: applicationURL, displayName: displayName(of: applicationURL))

        case .minimizeApplication(let spokenName):
            guard let spokenName else {
                guard let frontmostApplication = NSWorkspace.shared.frontmostApplication,
                      frontmostApplication.processIdentifier != ProcessInfo.processInfo.processIdentifier else { return nil }
                return .minimizeApplication(frontmostApplication)
            }
            guard let runningApplication = runningApplication(forSpokenName: spokenName) else { return nil }
            return .minimizeApplication(runningApplication)
        }
    }

    @MainActor
    private static func runningApplication(forSpokenName spokenName: String) -> NSRunningApplication? {
        let normalizedName = spokenName.lowercased()
        let aliasBundleIdentifier = bundleIdentifiersBySpokenName[normalizedName]
        return NSWorkspace.shared.runningApplications.first { runningApplication in
            guard runningApplication.activationPolicy == .regular else { return false }
            if let aliasBundleIdentifier, runningApplication.bundleIdentifier == aliasBundleIdentifier { return true }
            return runningApplication.localizedName?.lowercased() == normalizedName
        }
    }

    @MainActor
    private static func applicationURL(forSpokenName spokenName: String) -> URL? {
        let normalizedName = spokenName.lowercased()

        if normalizedName == "browser" || normalizedName == "nettleser" || normalizedName == "nettleseren" {
            return URL(string: "https://example.com").flatMap { NSWorkspace.shared.urlForApplication(toOpen: $0) }
        }

        // An app that is already running is reused instead of started again.
        if let runningApplication = runningApplication(forSpokenName: spokenName), let bundleURL = runningApplication.bundleURL {
            return bundleURL
        }

        if let bundleIdentifier = bundleIdentifiersBySpokenName[normalizedName],
           let applicationURL = NSWorkspace.shared.urlForApplication(withBundleIdentifier: bundleIdentifier) {
            return applicationURL
        }

        let applicationFolders = [
            URL(fileURLWithPath: "/Applications"),
            URL(fileURLWithPath: "/System/Applications"),
            URL(fileURLWithPath: "/System/Applications/Utilities"),
            URL(fileURLWithPath: "/Applications/Utilities"),
            FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Applications")
        ]
        for applicationFolder in applicationFolders {
            let folderContents = (try? FileManager.default.contentsOfDirectory(
                at: applicationFolder,
                includingPropertiesForKeys: nil,
                options: [.skipsHiddenFiles]
            )) ?? []
            // "Word" finds "Microsoft Word.app": an exact name wins, then a name that ends with the spoken words.
            let applicationBundles = folderContents.filter { $0.pathExtension.lowercased() == "app" }
            if let exactMatch = applicationBundles.first(where: {
                $0.deletingPathExtension().lastPathComponent.lowercased() == normalizedName
            }) {
                return exactMatch
            }
            let endingMatches = applicationBundles.filter {
                $0.deletingPathExtension().lastPathComponent.lowercased().hasSuffix(" " + normalizedName)
            }
            if endingMatches.count == 1 { return endingMatches[0] }
        }
        return nil
    }

    private static func displayName(of applicationURL: URL) -> String {
        applicationURL.deletingPathExtension().lastPathComponent
    }

    // MARK: - Carrying it out

    @MainActor
    static func perform(_ preparedCommand: PreparedLocalDesktopCommand) async throws {
        switch preparedCommand {
        case .openApplication(let applicationURL, let displayName):
            let openConfiguration = NSWorkspace.OpenConfiguration()
            openConfiguration.activates = true
            do {
                // Opening an app that is already running brings it to the
                // front, and restores its window if every window was minimized.
                let openedApplication = try await NSWorkspace.shared.openApplication(
                    at: applicationURL,
                    configuration: openConfiguration
                )
                if openedApplication.isHidden { openedApplication.unhide() }
            } catch {
                throw LocalDesktopCommandError(spokenReason: "I couldn't open \(displayName).")
            }

        case .openWebSite(let webSiteURL):
            guard NSWorkspace.shared.open(webSiteURL) else {
                throw LocalDesktopCommandError(spokenReason: "I couldn't open \(webSiteURL.host ?? "that site").")
            }

        case .minimizeApplication(let runningApplication):
            if minimizeFocusedWindow(of: runningApplication) { return }
            // Without the Accessibility permission, or for an app with no
            // window in focus, hiding the app is the closest thing.
            guard runningApplication.hide() else {
                throw LocalDesktopCommandError(
                    spokenReason: "I couldn't minimize \(runningApplication.localizedName ?? "that window")."
                )
            }
        }
    }

    @MainActor
    private static func minimizeFocusedWindow(of runningApplication: NSRunningApplication) -> Bool {
        guard AXIsProcessTrusted() else { return false }
        let applicationElement = AXUIElementCreateApplication(runningApplication.processIdentifier)

        for windowAttribute in [kAXFocusedWindowAttribute, kAXMainWindowAttribute] {
            var windowValue: CFTypeRef?
            let copyResult = AXUIElementCopyAttributeValue(applicationElement, windowAttribute as CFString, &windowValue)
            guard copyResult == .success, let windowValue, CFGetTypeID(windowValue) == AXUIElementGetTypeID() else { continue }
            let windowElement = windowValue as! AXUIElement
            let setResult = AXUIElementSetAttributeValue(windowElement, kAXMinimizedAttribute as CFString, kCFBooleanTrue)
            if setResult == .success { return true }
        }
        return false
    }

    // MARK: - Text helpers

    private static func firstCapture(of expression: NSRegularExpression, in text: String) -> String? {
        let textAsNSString = text as NSString
        guard let match = expression.firstMatch(in: text, range: NSRange(location: 0, length: textAsNSString.length)),
              match.numberOfRanges > 1, match.range(at: 1).location != NSNotFound else { return nil }
        let capture = textAsNSString.substring(with: match.range(at: 1)).trimmingCharacters(in: .whitespacesAndNewlines)
        return capture.isEmpty ? nil : capture
    }

    private static func removingMatches(of expression: NSRegularExpression, from text: String) -> String {
        expression.stringByReplacingMatches(
            in: text,
            range: NSRange(location: 0, length: (text as NSString).length),
            withTemplate: ""
        )
    }

    private static func makeExpression(_ pattern: String) -> NSRegularExpression {
        // The patterns are fixed strings in this file, so a failure here is a
        // programming mistake that the unit tests catch.
        try! NSRegularExpression(pattern: pattern, options: [.caseInsensitive])
    }
}
