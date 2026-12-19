//
//  leanring_buddyTests.swift
//  leanring-buddyTests
//
//  Created by thorfinn on 3/2/26.
//

import Foundation
import Testing
@testable import leanring_buddy

struct leanring_buddyTests {

    @Test func firstPermissionRequestUsesSystemPromptOnly() async throws {
        let presentationDestination = WindowPositionManager.permissionRequestPresentationDestination(
            hasPermissionNow: false,
            hasAttemptedSystemPrompt: false
        )

        #expect(presentationDestination == .systemPrompt)
    }

    @Test func repeatedPermissionRequestOpensSystemSettings() async throws {
        let presentationDestination = WindowPositionManager.permissionRequestPresentationDestination(
            hasPermissionNow: false,
            hasAttemptedSystemPrompt: true
        )

        #expect(presentationDestination == .systemSettings)
    }

    @Test func knownGrantedScreenRecordingPermissionSkipsTheGate() async throws {
        let shouldTreatPermissionAsGranted = WindowPositionManager.shouldTreatScreenRecordingPermissionAsGrantedForSessionLaunch(
            hasScreenRecordingPermissionNow: false,
            hasPreviouslyConfirmedScreenRecordingPermission: true
        )

        #expect(shouldTreatPermissionAsGranted)
    }

}

struct SpokenInputTests {

    @Test func severalCommandsInOneBreathAreSplit() {
        #expect(SpokenInput.splitIntoCommands("Hide Notes and open the calculator.") == ["Hide Notes", "open the calculator."])
        #expect(SpokenInput.splitIntoCommands("Open Safari, go to vg.no and then scroll down") == ["Open Safari", "go to vg.no", "scroll down"])
        #expect(SpokenInput.splitIntoCommands("Can you open Slack, then check my calendar") == ["Can you open Slack", "check my calendar"])
        #expect(SpokenInput.splitIntoCommands("Åpne Outlook og sjekk kalenderen min") == ["Åpne Outlook", "sjekk kalenderen min"])
        #expect(SpokenInput.splitIntoCommands("Open my mail and check my calendar") == ["Open my mail", "check my calendar"])
    }

    @Test func oneRequestStaysWhole() {
        #expect(SpokenInput.splitIntoCommands("Search for cats and dogs") == ["Search for cats and dogs"])
        #expect(SpokenInput.splitIntoCommands("Write salt and pepper") == ["Write salt and pepper"])
        #expect(SpokenInput.splitIntoCommands("Open Notes and Calculator") == ["Open Notes and Calculator"])
        #expect(SpokenInput.splitIntoCommands("I went to the shop and opened the door") == ["I went to the shop and opened the door"])
        #expect(SpokenInput.splitIntoCommands("Open Outlook and stop") == ["Open Outlook and stop"])
    }

    @Test func spokenInputIsSorted() {
        #expect(SpokenInput.classify("Stop.") == .stop)
        #expect(SpokenInput.classify("Never mind") == .stop)
        #expect(SpokenInput.classify("Hmm") == .aside)
        #expect(SpokenInput.classify("Yes please") == .answer)
        #expect(SpokenInput.classify("Nei takk") == .answer)
        #expect(SpokenInput.classify("What is this about?") == .question)
        #expect(SpokenInput.classify("Write hello there") == .dictation)
        #expect(SpokenInput.classify("Open Outlook") == .command)
        #expect(SpokenInput.classify("Stop the music in Spotify") == .command)
        #expect(SpokenInput.yesOrNoAnswer(in: "Ja") == true)
        #expect(SpokenInput.yesOrNoAnswer(in: "No thanks") == false)
        #expect(SpokenInput.yesOrNoAnswer(in: "Yes, and then open Outlook") == nil)
    }
}

struct LocalDesktopCommandTests {

    @Test func appsSitesMailAndCalendarAreRead() {
        #expect(LocalDesktopCommands.parse("Open Outlook") == .openApplication(named: "Outlook"))
        #expect(LocalDesktopCommands.parse("Can you open up the calculator for me?") == .openApplication(named: "calculator"))
        #expect(LocalDesktopCommands.parse("Switch to Visual Studio Code.") == .openApplication(named: "Visual Studio Code"))
        #expect(LocalDesktopCommands.parse("Åpne Safari") == .openApplication(named: "Safari"))
        #expect(LocalDesktopCommands.parse("Go to vg.no") == .openWebSite(URL(string: "https://vg.no")!))
        #expect(LocalDesktopCommands.parse("Open github.com/tgundhus/clicky") == .openWebSite(URL(string: "https://github.com/tgundhus/clicky")!))
        #expect(LocalDesktopCommands.parse("Open my mail") == .openMail)
        #expect(LocalDesktopCommands.parse("Check my calendar.") == .openCalendar)
        #expect(LocalDesktopCommands.parse("Sjekk kalenderen min") == .openCalendar)
    }

    @Test func minimizeIsRead() {
        #expect(LocalDesktopCommands.parse("Minimize Notes") == .minimizeApplication(named: "Notes"))
        #expect(LocalDesktopCommands.parse("Hide this window") == .minimizeApplication(named: nil))
        #expect(LocalDesktopCommands.parse("Minimer dette") == .minimizeApplication(named: nil))
    }

    @Test func widerRequestsGoToClaude() {
        #expect(LocalDesktopCommands.parse("Open the file I was working on") == nil)
        #expect(LocalDesktopCommands.parse("Show me how this works") == nil)
        #expect(LocalDesktopCommands.parse("Check this code for bugs") == nil)
        #expect(LocalDesktopCommands.parse("What is this about?") == nil)
        #expect(LocalDesktopCommands.parse("Open notes.txt") == nil)
        #expect(LocalDesktopCommands.parse("Hide the sidebar in Finder") == nil)
    }
}
