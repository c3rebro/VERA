/// <summary>
/// Rules about findings that the CODE enforces, whatever the model answered. The model proposes; these decide where a proposal is not safe.
/// They cost no model call and are covered by unit tests.
/// </summary>
public static class FindingRules
{
    // How a finding relates to the owner (the model's "involvement" for an action or an open decision).
    public const string OwnerDoes = "owner_does";      // the owner has to do it
    public const string OwnerWaits = "owner_waits";    // somebody else has to do it and the owner depends on it (asked for it, was promised it)
    public const string OthersOnly = "others_only";    // between other people: the owner only reads along
    public const string Unclear = "";                  // not told (older findings, decisions, or the model could not tell)

    public static string Clean(string? involvement) => involvement is OwnerDoes or OwnerWaits or OthersOnly ? involvement : Unclear;

    /// <summary>
    /// Settles the involvement of every new finding of one analyzed mail.
    ///  - the owner is named as the one who has to act: owner_does, whatever else was said;
    ///  - nobody is named: never others_only - "no owner named" must stay visible, because the owner may be meant and the name was not recognized;
    ///  - somebody else is named, and the owner is only in CC and not addressed in the text: others_only, even if the model said otherwise;
    ///  - somebody else is named in a mail the OWNER wrote: others_only would be wrong, the owner asked for it and therefore waits for it.
    /// </summary>
    public static void ApplyInvolvement(MailAnalysis a, MailRow mail, OwnerIdentity me)
    {
        var role = me.RoleIn(mail.Direction, mail.ToAddr, mail.CcAddr);
        var addressed = role == "cc" && me.Mentions(mail.Body);   // a copy, but the text speaks to the owner: stay careful
        foreach (var item in a.NewItems)
        {
            var v = Clean(item.Involvement);
            var hasOwner = !string.IsNullOrWhiteSpace(item.Owner);
            if (item.Kind == "decision_made") v = Unclear;
            else if (hasOwner && me.IsOwnerName(item.Owner)) v = OwnerDoes;
            else if (!hasOwner) { if (v == OthersOnly) v = Unclear; }
            else
            {
                if (v == OwnerDoes) v = Unclear;                        // somebody else is named, so it is not the owner's to do
                if (role == "cc" && !addressed) v = OthersOnly;
                else if (mail.Direction == "sent" && v == OthersOnly) v = OwnerWaits;
            }
            item.Involvement = v;
        }
    }

    /// <summary>The text of a finding is read as a task: the owner is "you" in it, never a third person ("Answer your question", not "Answer Jane Doe's question").</summary>
    public static void UseYouForTheOwner(MailAnalysis a, OwnerIdentity me)
    {
        foreach (var item in a.NewItems) item.Text = me.SpeakOfOwnerAsYou(item.Text);
    }

    /// <summary>
    /// May a mail close an open finding on its own? Only when it belongs to the same conversation or the same project - a reply about
    /// "the SDK package" for one customer must not close a similar finding of another customer. Notices without any project may close
    /// each other inside the same category. Everything else is only suggested to the owner.
    /// </summary>
    public static bool MayResolve(string? findingConversation, string? findingProject, string? findingTopic,
                                  string? mailConversation, string? mailProject, string? mailTopic)
    {
        if (!string.IsNullOrEmpty(mailConversation) && string.Equals(findingConversation, mailConversation, StringComparison.Ordinal)) return true;
        var fp = findingProject?.Trim() ?? "";
        var mp = mailProject?.Trim() ?? "";
        if (fp.Length > 0 && string.Equals(fp, mp, StringComparison.OrdinalIgnoreCase)) return true;
        return fp.Length == 0 && mp.Length == 0 && !string.IsNullOrEmpty(findingTopic) && findingTopic == mailTopic;
    }
}
