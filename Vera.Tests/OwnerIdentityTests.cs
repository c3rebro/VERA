using Xunit;

public class OwnerIdentityTests
{
    [Theory]
    [InlineData("Jane Doe", true)]
    [InlineData("Doe, Jane", true)]
    [InlineData("jane doe", true)]
    [InlineData("Dr. Jane Doe", true)]
    [InlineData("Jane Doe (Example Corp)", true)]
    [InlineData("Doe, Jane (Example Corp)", true)]
    [InlineData("you", true)]
    [InlineData("The mailbox owner", true)]
    [InlineData("Alex Rivera / Jane Doe", true)]
    [InlineData("Alex Rivera, Jane Doe", true)]
    [InlineData("Alex Rivera and Jane Doe", true)]
    [InlineData("Alex Rivera und Jane Doe", true)]
    // a first name or a last name alone does not identify the owner: colleagues share them
    [InlineData("Jane", false)]
    [InlineData("Doe", false)]
    [InlineData("Jane Ortner", false)]
    [InlineData("Alex Rivera", false)]
    // two other people whose names happen to contain "Jane" and "Doe" are not the owner
    [InlineData("Jane Ortner, John Doe", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsOwnerName(string? text, bool expected) => Assert.Equal(expected, TestData.Jane().IsOwnerName(text));

    [Fact]
    public void AFirstNameCountsOnlyWhenTheOwnerListedItOnPurpose()
    {
        var withAlias = new OwnerIdentity("Jane Doe", aliases: ["Jane"]);
        Assert.True(withAlias.IsOwnerName("Jane"));
        Assert.False(withAlias.IsOwnerName("Janet"));
    }

    [Theory]
    [InlineData("Doe, Jane", "Jane Doe")]
    [InlineData("Jane Doe", "Jane Doe")]
    [InlineData("\"Doe, Jane\"", "Jane Doe")]
    [InlineData("Doe, Jane, Dr.", "Doe, Jane, Dr.")]   // not a plain "Last, First": left alone
    public void ReadableFlipsLastCommaFirst(string raw, string expected) => Assert.Equal(expected, OwnerIdentity.Readable(raw));

    [Fact]
    public void WithoutAnyNameTheOwnerIsUnknownAndNothingIsAssumed()
    {
        var nobody = new OwnerIdentity("the mailbox owner");
        Assert.False(nobody.IsKnown);
        Assert.Equal(OwnerIdentity.Unknown, nobody.DisplayName);
        Assert.Equal("unknown", nobody.RoleIn("received", "Rivera, Alex", "Doe, Jane"));
        Assert.False(nobody.IsOwnerName("Jane Doe"));
        Assert.True(nobody.IsOwnerName("you"));
    }

    // ---- how the owner takes part in a mail

    [Theory]
    [InlineData("received", "Doe, Jane", "", "to")]
    [InlineData("received", "Rivera, Alex; Doe, Jane", "", "to")]
    [InlineData("received", "Rivera, Alex", "Ortega, Sam; Doe, Jane", "cc")]
    [InlineData("received", "Rivera, Alex", "Ortega, Sam", "not_listed")]    // a recipient list is known and the owner is not in it
    [InlineData("received", "Rivera, Alex", null, "unknown")]                // no CC recorded (mail read before CC was captured)
    [InlineData("received", "Rivera, Alex", "", "unknown")]
    [InlineData("sent", "Rivera, Alex", "", "sender")]
    [InlineData("received", "jane.doe@example.com", "", "to")]                // by address
    [InlineData("received", "Jane Ortner", "", "unknown")]                    // the other Jane is not the owner
    public void RoleIn(string direction, string? to, string? cc, string expected) => Assert.Equal(expected, TestData.Jane().RoleIn(direction, to, cc));

    [Fact]
    public void MentionsFindsTheOwnerInTheNewTextOnly()
    {
        var jane = TestData.Jane();
        Assert.True(jane.Mentions("Hello Jane,\n\ncould you check this?"));
        Assert.True(jane.Mentions("Hello Doe, thanks."));
        Assert.False(jane.Mentions("Hello Alex,\n\nplease send the file to the customer."));
        // the name appears only in the quoted history: that is not addressing the owner
        Assert.False(jane.Mentions("Hello Alex,\n\nplease send the file to the customer today.\n\nFrom: Doe, Jane\nSent: Monday\nSubject: file"));
        Assert.False(jane.Mentions("Hello Alex,\n\nplease send the file to the customer today.\n\n> Jane wrote that it is fine"));
        Assert.False(jane.Mentions(null));
    }

    // ---- building the identity from what VERA knows

    [Fact]
    public void TheSentMailsShowWhoTheOwnerIs()
    {
        var senders = new[]
        {
            new SenderCount { FromAddr = "Doe, Jane <jane.doe@example.com>", N = 52 },
            // Outlook sometimes returns an internal Exchange path instead of a name: same address, no usable name
            new SenderCount { FromAddr = "/O=EXCHANGELABS/OU=GROUP/CN=RECIPIENTS/CN=DOE, JANE <jane.doe@example.com>", N = 1 },
            new SenderCount { FromAddr = "Shared Mailbox <integration@example.com>", N = 3 },
        };
        var me = OwnerIdentity.Build("the mailbox owner", null, null, senders);
        Assert.Equal("Jane Doe", me.DisplayName);
        Assert.Contains("jane.doe@example.com", me.Addresses);
        Assert.DoesNotContain("integration@example.com", me.Addresses);
        Assert.True(me.IsOwnerName("Doe, Jane"));
        Assert.False(me.IsOwnerName("Shared Mailbox"));
        Assert.True(me.IsKnown);
    }

    [Fact]
    public void WhatTheOwnerTypedBeatsWhatTheMailsShow()
    {
        var senders = new[] { new SenderCount { FromAddr = "Doe, Jane <jane.doe@example.com>", N = 10 } };
        var me = OwnerIdentity.Build("Jane M. Doe-Smith", ["Jane"], ["jane@other.example"], senders);
        Assert.Equal("Jane M. Doe-Smith", me.DisplayName);
        Assert.True(me.IsOwnerName("Jane"));                        // typed as an alias
        Assert.Contains("jane@other.example", me.Addresses);
        Assert.Contains("jane.doe@example.com", me.Addresses);      // the sent mails still add the address they were sent from
    }

    [Fact]
    public void NoSentMailsAndNoNameLeavesTheOwnerUnknown()
    {
        var me = OwnerIdentity.Build("the mailbox owner", null, null, []);
        Assert.False(me.IsKnown);
        Assert.Equal(OwnerIdentity.Unknown, me.DisplayName);
    }

    [Theory]
    [InlineData("Answer Jane Doe's question on the lock flow", "Answer your question on the lock flow")]
    [InlineData("Tell Jane Doe if the id is blocked", "Tell you if the id is blocked")]
    [InlineData("Send Doe, Jane the package", "Send you the package")]
    [InlineData("Jane Doe's question is still open", "Your question is still open")]
    [InlineData("Wait. Jane Doe asked for the file", "Wait. You asked for the file")]
    [InlineData("Ask Jane Ortner to check it", "Ask Jane Ortner to check it")]                // another person with the same first name
    [InlineData("Ask Jane for the file", "Ask Jane for the file")]                            // a first name alone is never replaced
    [InlineData("Tell Alex Rivera about it", "Tell Alex Rivera about it")]
    [InlineData("", "")]
    public void TheOwnerIsYouInTheTextOfAFinding(string text, string expected) => Assert.Equal(expected, TestData.Jane().SpeakOfOwnerAsYou(text));

    [Fact]
    public void NothingIsReplacedWhileTheOwnerIsUnknown() =>
        Assert.Equal("Tell Jane Doe about it", new OwnerIdentity("the mailbox owner").SpeakOfOwnerAsYou("Tell Jane Doe about it"));

    [Fact]
    public void ThePromptLineNamesTheOwner()
    {
        var line = new OwnerIdentity("Jane Doe", ["Doe, Jane"], ["jane.doe@example.com"]).PromptLine();
        Assert.Contains("Jane Doe", line);
        Assert.Contains("jane.doe@example.com", line);
        Assert.Contains("Doe, Jane", line);
    }
}
