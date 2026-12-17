using System;

namespace Clicky;

internal static class ChatIntentChecks
{
    internal static void Run()
    {
        static void Expect(string input, string recipient, string body, bool send, bool paraphrased = false, string? app = null)
        {
            var expected = new ChatIntent(recipient, body, send, paraphrased, app);
            var actual = ChatIntent.Parse(input);
            if (actual != expected || !ChatIntent.IsPrivateRequest(input))
                throw new Exception($"Unexpected local chat classification for {input}: {actual}, expected {expected}.");
        }
        Expect("Kan du sende melding til Sondre og spørre om han har noen planer for jul?",
            "Sondre", "Har du noen planer for jul?", true, true);
        Expect("Hei Glide, kan du sende en melding til Sondre på Battle.net og spørre ham om han er ledig i kveld?",
            "Sondre", "Er du ledig i kveld?", true, true, "Battle.net");
        Expect("Kan du sende Sondre en melding og spørre om han vil spille?",
            "Sondre", "Vil du spille?", true, true);
        Expect("Send melding til Sondre og hør om han har tid", "Sondre", "Har du tid?", true, true);
        Expect("Send melding til Sondre og spør han om han kommer i morgen", "Sondre", "Kommer du i morgen?", true, true);
        Expect("Send melding til Sondre og spør: Kommer du i morgen?", "Sondre", "Kommer du i morgen?", true);
        Expect("På Battle.net, spør Lars Christian om han kan komme i morgen.",
            "Lars Christian", "Kan du komme i morgen?", false, true, "Battle.net");
        Expect("Skriv til Anne-Marie på Discord: «Hei, hvordan går det?»",
            "Anne-Marie", "Hei, hvordan går det?", false, app: "Discord");
        Expect("Send melding til Kåre: «Jeg bruker Teams og Slack.»",
            "Kåre", "Jeg bruker Teams og Slack.", true);
        Expect("Skriv til Johan på Teams: «Hei, hvordan går det?»",
            "Johan", "Hei, hvordan går det?", false, app: "Teams");
        Expect("Message Alex Morgan on Mattermost: Hi!",
            "Alex Morgan", "Hi!", false, app: "Mattermost");
        Expect("Send a message to Alex in MS Teams: Hi!", "Alex", "Hi!", true, app: "Teams");
        Expect("Send a message to Alex on Gmail: Hi!", "Alex", "Hi!", true, app: "Gmail");
        Expect("Send a message to Alex via Outlook: Hi!", "Alex", "Hi!", true, app: "Email");
        Expect("Send en melding til Alex på e-post: Hei!", "Alex", "Hei!", true, app: "Email");
        Expect("Please send a direct message to Sondre and ask if he has any plans for Christmas?",
            "Sondre", "Do you have any plans for Christmas?", true, true);
        Expect("Could you send Anne O’Neill a message on Slack saying “I’ll join in five.”",
            "Anne O’Neill", "I’ll join in five.", true, app: "Slack");
        Expect("Ask Sondre whether he wants to play tonight.", "Sondre", "Do you want to play tonight?", false, true);
        Expect("Send a message to Alex: \"Don't delete my file!\"", "Alex", "Don't delete my file!", true);
        Expect("Send en melding til Sondre", "Sondre", "", false);
        Expect("Send a message to Robin", "Robin", "", false);

        foreach (string request in new[]
        {
            "Ikke send melding til Sondre: Hei!", "Kan du ikke sende en melding til Sondre?",
            "Send melding til Sondre eller Per: Hei", "Send en melding til Sondre, Per: Hei!",
            "Send melding til Sondre, ikke Per: Hei!", "Send melding til Sondre: /leave",
            "Send melding til Sondre og spør om han ikke kommer", "Send melding til Sondre: «Hei» og send til Per",
            "Send melding til Sondre og spørre om han har tid og send til Kari",
            "Send melding til Sondre: hei, vent, ikke send den", "Send a message to Alex and ask Lina if she has plans",
            "Send a message to Alex: hi, wait", "Send a message to Alex: hi, cancel",
            "Send melding til Alex: Hei! Avbryt", "Send melding til Alex: Hei bare hvis han kommer",
            "Send a message to Alex: Hi on Slack", "Send til Alex: Hei på Teams",
            "Send a message to Alex: \"Hi\" and tell Mia \"Bye\"",
            "Send melding til Sondre: «Hei", "DM Alex: one\ntwo", "Message Tom: \u202e hidden",
            "Send a message to Alex and Jordan: Hi", "Don't send a message to Robin: Hi!",
            "On Slack, send a message to Alex via Discord: Hi", "Send a message to Bob if he is online",
            "Send melding til @alle: hei", "Kan du sende en melding til?", "Send a message to the group: hi",
            "Send a message to Robin: " + new string('x', 501)
        })
            if (ChatIntent.Parse(request) != null || !ChatIntent.IsPrivateRequest(request))
                throw new Exception($"Unclear private message escaped its guard: {request}");

        foreach (string request in new[]
        {
            "What game version do you think I'm playing?", "What about the second one?",
            "How do I send a message in Battle.net?", "What does this error message mean?",
            "Tell me about Saturn", "Open Slack", "Kan du forklare dette?", "Spør ChatGPT om WoW",
            "What version of WoW am I using?", "Tell me how to play", "Skriv i Notisblokk: Hei"
        })
            if (ChatIntent.Parse(request) != null || ChatIntent.IsPrivateRequest(request))
                throw new Exception($"Unrelated request treated as a direct message: {request}");
        Console.WriteLine("Direct messages, local paraphrases, app scope and ambiguous recipient guards passed.");
    }
}
