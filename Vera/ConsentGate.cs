/// <summary>
/// The consent gate in one place. Real mail content only goes to the model when the user switched that on (<c>Assistant:AllowRealMailToModel</c>)
/// AND, if <c>Assistant:RequiredModelSuffix</c> is set, the model's name ends in it (for example "-zdr", a zero-data-retention variant that some
/// gateways offer; empty = no such rule). The buttons and every scheduled run ask this before
/// they send anything. The flag is deliberately a setting in the configuration file and not on the Settings page.
/// </summary>
public class ConsentGate(bool useOutlook, bool allowRealMailToModel, string model, string requiredModelSuffix)
{
    /// <summary>Null when the model may be used; otherwise the reason it is blocked.</summary>
    public string? Check()
    {
        if (useOutlook && !allowRealMailToModel)
            return "Blocked: this would send real mail content to the model. Set Assistant:AllowRealMailToModel=true " +
                   "once you have cleared whether your data policy allows it. Use /api/source/check to test the reader without the model.";
        if (useOutlook && requiredModelSuffix.Length > 0 && !model.EndsWith(requiredModelSuffix, StringComparison.OrdinalIgnoreCase))
            return $"Blocked: real mail may only go to a model whose name ends in '{requiredModelSuffix}' (Assistant:RequiredModelSuffix).";
        return null;
    }
}
