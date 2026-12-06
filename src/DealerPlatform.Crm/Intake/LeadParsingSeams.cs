using MimeKit;

namespace DealerPlatform.Crm.Intake;

/// <summary>
/// The ADF parser as the intake endpoints call it (a seam, so a parser defect can be simulated). The endpoints treat any exception
/// from it as a <c>parse-error</c> rejection: the raw bytes are still stored.
/// </summary>
public interface IAdfLeadParser
{
    AdfParseResult Parse(Stream xml, long maxBytes);
}

/// <summary><see cref="AdfParser.Parse"/>.</summary>
public sealed class AdfLeadParser : IAdfLeadParser
{
    public AdfParseResult Parse(Stream xml, long maxBytes) => AdfParser.Parse(xml, maxBytes);
}

/// <summary>
/// <see cref="MimeLeadExtractor.Extract"/> as the email endpoint calls it (a seam). Any exception from it is a <c>parse-error</c>
/// rejection: the raw message is still stored.
/// </summary>
public interface IMimeLeadExtractor
{
    MimeLeadExtract Extract(MimeMessage message);
}

/// <summary><see cref="MimeLeadExtractor.Extract"/>.</summary>
public sealed class DefaultMimeLeadExtractor : IMimeLeadExtractor
{
    public MimeLeadExtract Extract(MimeMessage message) => MimeLeadExtractor.Extract(message);
}
