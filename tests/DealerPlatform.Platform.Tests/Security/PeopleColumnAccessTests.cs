using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace DealerPlatform.Platform.Tests.Security;

/// <summary>
/// People data encryption, Task 5 (spec E3, E8): the people directory is the single reader of a person's name and address.
/// <list type="bullet">
/// <item>Source (Roslyn syntax, so comments and strings never count): only the people core and the listed files name the encrypted people
/// columns or their purposes; no string literal is SQL naming <c>platform.User</c> together with a name or address column outside them;
/// no log template names an address or a mail domain.</item>
/// <item>Compiled code (System.Reflection.Metadata over the built assemblies, mapped to source lines through their portable PDBs): only the
/// people core reads a <c>platform.User</c> name, address or encrypted column, in code or in a LINQ expression tree. The one ruled exception
/// is <c>AdminEndpoints.PersonWithAddressAsync</c>'s plain fallback (removed in Task 7).</item>
/// </list>
/// Each fact proves that it sees what it looks for (required hits, a planted sample), so none can pass by scanning nothing.
/// Not covered (stated limit): a name or address read through a string (<c>EF.Property</c>, <c>entry.Property("Email")</c>).
/// </summary>
public sealed class PeopleColumnAccessTests
{
    private static readonly string[] EncryptedNames = ["EmailEncrypted", "DisplayNameEncrypted", "EmailFingerprint", "PersonEmail", "PersonDisplayName"];

    /// <summary>Files allowed to name the encrypted columns (paths relative to the repository root); a folder ends with a slash.</summary>
    private static readonly string[] AllowedToName =
    [
        "src/DealerPlatform.Data/Platform/User.cs",
        "src/DealerPlatform.Security/People/",
        "src/DealerPlatform.Security/Encryption/Purposes.cs",
        "src/DealerPlatform.Identity/IdentityInvite.cs",
        "src/DealerPlatform.Identity/InviteService.cs",
        "src/DealerPlatform.Api/Endpoints/OpsEndpoints.cs",
        // People data encryption Task 6: the migrator's backfill and --verify-people read and write the people columns with plain SQL (they
        // must upgrade a database the EF model no longer matches); values are encrypted and decrypted by the people core.
        "src/DealerPlatform.Migrator/PeopleBackfill.cs",
    ];

    /// <summary>The getters of <c>platform.User</c> that carry a person's name or address, plain or encrypted.</summary>
    private static readonly HashSet<string> PersonGetters =
        ["get_Email", "get_DisplayName", "get_EmailEncrypted", "get_DisplayNameEncrypted", "get_EncryptionKeyId", "get_EmailFingerprint"];

    private const string UserType = "DealerPlatform.Data.Platform.User";

    /// <summary>Files whose compiled code may read those getters.</summary>
    private static readonly string[] AllowedToRead = ["src/DealerPlatform.Data/Platform/User.cs", "src/DealerPlatform.Security/People/"];

    /// <summary>The ruled exception (until Task 7): the plain-address fallback of the address lookup.</summary>
    private const string PlainFallbackFile = "src/DealerPlatform.Api/Endpoints/Admin/AdminEndpoints.PeopleWrites.cs";
    private const string PlainFallbackMember = "PersonWithAddressAsync";

    private static readonly string[] ForbiddenTemplateTokens = ["{RecipientDomain}", "{Email}", "{Address}"];

    // ---------------------------------------------------------------- facts

    [Fact]
    public void Only_the_people_core_names_the_encrypted_people_columns()
    {
        var hits = SourceFiles().SelectMany(f => NamedIdentifiers(File.ReadAllText(Path.Combine(Root, f))).Select(h => (File: f, h.Line, h.Name))).ToList();

        var outside = hits.Where(h => !IsAllowed(h.File, AllowedToName)).Select(h => $"{h.File}:{h.Line} {h.Name}").ToList();
        Assert.True(outside.Count == 0, "Outside the people core: " + string.Join("; ", outside));
        // Not vacuous: every allowed file exists, and the files that must name them are seen to.
        foreach (var allowed in AllowedToName)
            Assert.True(allowed.EndsWith('/') ? Directory.Exists(Path.Combine(Root, allowed)) : File.Exists(Path.Combine(Root, allowed)), allowed);
        foreach (var required in new[] { "src/DealerPlatform.Data/Platform/User.cs", "src/DealerPlatform.Security/People/PeopleDirectory.cs",
                     "src/DealerPlatform.Security/People/PeopleWriter.cs", "src/DealerPlatform.Security/Encryption/Purposes.cs",
                     "src/DealerPlatform.Api/Endpoints/OpsEndpoints.cs", "src/DealerPlatform.Identity/IdentityInvite.cs",
                     "src/DealerPlatform.Migrator/PeopleBackfill.cs" })
            Assert.Contains(hits, h => h.File == required);
    }

    [Fact]
    public void The_identifier_scan_ignores_comments_and_strings_and_sees_code()
    {
        Assert.Empty(NamedIdentifiers("""
            // u.EmailEncrypted
            /// <see cref="User.DisplayNameEncrypted"/>
            /* EmailFingerprint */
            class C { string s = "EmailEncrypted"; string t = $"{1} PersonEmail"; }
            """));
        Assert.Equal(["EmailEncrypted", "PersonDisplayName"], NamedIdentifiers("""
            class C { object M(dynamic u) => (u.EmailEncrypted, Purposes.PersonDisplayName); }
            """).Select(h => h.Name));
    }

    [Fact]
    public void Only_the_people_core_reads_a_persons_name_or_address()
    {
        var assemblies = ScannedAssemblies();
        var reads = assemblies.SelectMany(ReadsOfPersonGetters).ToList();

        var outside = reads
            .Where(r => !IsAllowed(r.File, AllowedToRead) && !(r.File == PlainFallbackFile && r.Member.Contains(PlainFallbackMember, StringComparison.Ordinal)))
            .Select(r => $"{r.File}:{r.Line} {r.Member} reads User.{r.Getter[4..]}").Distinct().ToList();
        Assert.True(outside.Count == 0, "Read outside the people directory: " + string.Join("; ", outside));

        // Not vacuous: every server assembly is scanned (with its symbols), the directory's own reads are seen, and so is the ruled fallback,
        // which reads the address only inside a LINQ expression tree (so expression trees are seen too).
        var expected = Directory.GetFiles(Path.Combine(Root, "src"), "*.csproj", SearchOption.AllDirectories)
            .Select(Path.GetFileNameWithoutExtension).Where(n => n is not ("DealerPlatform.AppHost")).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(expected, assemblies.Select(Path.GetFileNameWithoutExtension).Order(StringComparer.Ordinal).ToList());
        Assert.Contains(reads, r => r.File == "src/DealerPlatform.Security/People/PeopleDirectory.cs" && r.Getter == "get_EmailEncrypted");
        Assert.Contains(reads, r => r.File == PlainFallbackFile && r.Member.Contains(PlainFallbackMember, StringComparison.Ordinal) && r.Getter == "get_Email");
    }

    [Fact]
    public void No_string_outside_the_people_core_is_SQL_reading_a_persons_name_or_address()
    {
        var hits = SourceFiles().SelectMany(f => SqlNamingPeopleColumns(File.ReadAllText(Path.Combine(Root, f))).Select(line => (File: f, Line: line))).ToList();
        var outside = hits.Where(h => !IsAllowed(h.File, AllowedToName)).Select(h => $"{h.File}:{h.Line}").ToList();
        Assert.True(outside.Count == 0, "SQL naming a person's name or address: " + string.Join("; ", outside));

        // Not vacuous: a planted query is found, in a plain, a verbatim and a raw string, and comments are not.
        Assert.Equal(3, SqlNamingPeopleColumns("""
            class C
            {
                string a = "SELECT u.DisplayName FROM platform.[User] AS u";
                string b = @"SELECT Email FROM platform.User";
                string c = $$\"\"\"
                    SELECT u.Email FROM platform.[User] AS u WHERE u.Id = {{1}}
                    \"\"\";
                // SELECT u.Email FROM platform.[User]
                string d = "SELECT u.Status FROM platform.[User] AS u";
            }
            """.Replace("\\\"", "\"", StringComparison.Ordinal)).Count);
    }

    [Fact]
    public void No_log_template_names_an_address_or_a_mail_domain()
    {
        var templates = SourceFiles().SelectMany(f => LogTemplates(File.ReadAllText(Path.Combine(Root, f))).Select(t => (File: f, t.Line, t.Text))).ToList();
        var naming = templates.Where(t => ForbiddenTemplateTokens.Any(token => t.Text.Contains(token, StringComparison.OrdinalIgnoreCase)))
            .Select(t => $"{t.File}:{t.Line}").ToList();
        Assert.True(naming.Count == 0, "Log template naming an address or a mail domain: " + string.Join("; ", naming));

        // Not vacuous: the scan finds the code base's templates, and a planted one is caught.
        Assert.True(templates.Count >= 100, $"Only {templates.Count} log templates found.");
        var planted = LogTemplates("""
            partial class C
            {
                [LoggerMessage(Level = LogLevel.Information, Message = "Sent to {Email}.")]
                static partial void A(ILogger logger, string email);
                [LoggerMessage(LogLevel.Warning, "Domain {RecipientDomain}")]
                static partial void B(ILogger logger, string domain);
                void D(ILogger logger) => logger.LogInformation("Mailbox {Address}", "x");
            }
            """);
        Assert.Equal(3, planted.Count(t => ForbiddenTemplateTokens.Any(token => t.Text.Contains(token, StringComparison.OrdinalIgnoreCase))));
    }

    // ---------------------------------------------------------------- source

    private static readonly string Root = RepositoryRoot();

    private static string RepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "DealerPlatform.sln")))
                return dir.FullName;
        throw new InvalidOperationException($"No DealerPlatform.sln above {AppContext.BaseDirectory}.");
    }

    /// <summary>Every C# file under <c>src</c>, outside <c>Migrations</c>, <c>bin</c>, <c>obj</c> and <c>node_modules</c>, relative with forward slashes.</summary>
    private static List<string> SourceFiles()
    {
        var files = Directory.GetFiles(Path.Combine(Root, "src"), "*.cs", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(Root, f).Replace('\\', '/'))
            .Where(f => !f.Split('/').Any(part => part is "Migrations" or "bin" or "obj" or "node_modules"))
            .ToList();
        Assert.True(files.Count > 300, $"Only {files.Count} source files found.");
        return files;
    }

    private static bool IsAllowed(string file, IEnumerable<string> allowed) =>
        allowed.Any(a => a.EndsWith('/') ? file.StartsWith(a, StringComparison.Ordinal) : file == a);

    private static SyntaxNode Parse(string source) => CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview)).GetRoot();

    private static int LineOf(SyntaxNode node) => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

    private static int LineOf(SyntaxToken token) => token.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

    private static List<(int Line, string Name)> NamedIdentifiers(string source) =>
        [.. Parse(source).DescendantTokens()
            .Where(t => t.IsKind(SyntaxKind.IdentifierToken) && EncryptedNames.Contains(t.ValueText, StringComparer.Ordinal))
            .Select(t => (LineOf(t), t.ValueText))];

    private static readonly Regex UserTable = new(@"platform\.(\[User\]|User)(?![\w])", RegexOptions.CultureInvariant);
    private static readonly Regex PeopleColumn = new(@"(?<![\w])(DisplayName|Email)(?![\w])", RegexOptions.CultureInvariant);

    /// <summary>The lines of string literals (plain, verbatim, raw, interpolated) that name <c>platform.User</c> and a name or address column.</summary>
    private static List<int> SqlNamingPeopleColumns(string source) =>
        [.. Parse(source).DescendantNodes()
            .Where(n => n is LiteralExpressionSyntax { RawKind: (int)SyntaxKind.StringLiteralExpression } or InterpolatedStringExpressionSyntax)
            .Where(n => n.Parent is not InterpolatedStringExpressionSyntax)
            .Select(n => (Node: n, Text: n.ToString()))
            .Where(x => UserTable.IsMatch(x.Text) && PeopleColumn.IsMatch(x.Text))
            .Select(x => LineOf(x.Node))];

    private static readonly HashSet<string> LogMethods =
        ["Log", "LogTrace", "LogDebug", "LogInformation", "LogWarning", "LogError", "LogCritical"];

    /// <summary>Every <c>[LoggerMessage]</c> template and every string literal passed to an <c>ILogger.Log*</c> call.</summary>
    private static List<(int Line, string Text)> LogTemplates(string source)
    {
        var root = Parse(source);
        var found = new List<(int, string)>();
        foreach (var attribute in root.DescendantNodes().OfType<AttributeSyntax>())
        {
            var name = attribute.Name.ToString();
            if (name is not ("LoggerMessage" or "LoggerMessageAttribute") && !name.EndsWith(".LoggerMessage", StringComparison.Ordinal))
                continue;
            foreach (var argument in attribute.ArgumentList?.Arguments ?? default)
                if (argument.Expression is LiteralExpressionSyntax { RawKind: (int)SyntaxKind.StringLiteralExpression } literal)
                    found.Add((LineOf(literal), literal.Token.ValueText));
        }

        foreach (var call in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (call.Expression is not MemberAccessExpressionSyntax member || !LogMethods.Contains(member.Name.Identifier.ValueText))
                continue;
            foreach (var argument in call.ArgumentList.Arguments)
                if (argument.Expression is LiteralExpressionSyntax { RawKind: (int)SyntaxKind.StringLiteralExpression } literal)
                    found.Add((LineOf(literal), literal.Token.ValueText));
        }

        return found;
    }

    // ---------------------------------------------------------------- compiled code

    /// <summary>The server assemblies beside the tests (every DealerPlatform assembly but the test ones), each with its portable PDB.</summary>
    private static List<string> ScannedAssemblies()
    {
        var all = Directory.GetFiles(AppContext.BaseDirectory, "DealerPlatform.*.dll")
            .Where(f => Path.GetFileNameWithoutExtension(f) is not ("DealerPlatform.Testing" or "DealerPlatform.Testing.Api" or "DealerPlatform.Platform.Tests"))
            .ToList();
        foreach (var dll in all)
            Assert.True(File.Exists(Path.ChangeExtension(dll, ".pdb")), $"No symbols for {Path.GetFileName(dll)}.");
        return all;
    }

    private sealed record Read(string File, int Line, string Member, string Getter);

    private static readonly Dictionary<short, OperandType> Operands = typeof(OpCodes).GetFields()
        .Select(f => (OpCode)f.GetValue(null)!).ToDictionary(o => o.Value, o => o.OperandType);

    private static readonly HashSet<ILOpCode> TokenReaders = [ILOpCode.Call, ILOpCode.Callvirt, ILOpCode.Ldtoken, ILOpCode.Ldftn, ILOpCode.Ldvirtftn, ILOpCode.Newobj];

    /// <summary>Every instruction of <paramref name="dll"/> that calls, or takes the token of, a person getter of <c>platform.User</c>.</summary>
    private static List<Read> ReadsOfPersonGetters(string dll)
    {
        using var peStream = File.OpenRead(dll);
        using var pe = new PEReader(peStream);
        var md = pe.GetMetadataReader();
        using var pdbStream = File.OpenRead(Path.ChangeExtension(dll, ".pdb"));
        using var pdbProvider = MetadataReaderProvider.FromPortablePdbStream(pdbStream);
        var pdb = pdbProvider.GetMetadataReader();

        var reads = new List<Read>();
        foreach (var handle in md.MethodDefinitions)
        {
            var method = md.GetMethodDefinition(handle);
            if (method.RelativeVirtualAddress == 0)
                continue;
            var il = pe.GetMethodBody(method.RelativeVirtualAddress).GetILReader();
            while (il.RemainingBytes > 0)
            {
                var offset = il.Offset;
                var first = il.ReadByte();
                var code = first == 0xFE ? (ILOpCode)(0xFE00 | il.ReadByte()) : (ILOpCode)first;
                if (!Operands.TryGetValue(unchecked((short)code), out var operand))
                    throw new InvalidOperationException($"Unknown opcode {(int)code:X} at {offset} in {MemberName(md, method)} of {Path.GetFileName(dll)}.");
                if (TokenReaders.Contains(code))
                {
                    var token = il.ReadInt32();
                    if (PersonGetter(md, MetadataTokens.EntityHandle(token)) is { } getter)
                    {
                        var (file, line) = SourceOf(pdb, handle, offset);
                        reads.Add(new Read(file, line, MemberName(md, method), getter));
                    }
                }
                else
                {
                    Skip(ref il, operand);
                }
            }
        }

        return reads;
    }

    private static void Skip(ref BlobReader il, OperandType operand)
    {
        switch (operand)
        {
            case OperandType.InlineNone:
                break;
            case OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar:
                il.Offset += 1;
                break;
            case OperandType.InlineVar:
                il.Offset += 2;
                break;
            case OperandType.InlineI8 or OperandType.InlineR:
                il.Offset += 8;
                break;
            case OperandType.InlineSwitch:
                var targets = il.ReadInt32();
                il.Offset += 4 * targets;
                break;
            default:
                il.Offset += 4;
                break;
        }
    }

    private static string? PersonGetter(MetadataReader md, EntityHandle handle)
    {
        switch (handle.Kind)
        {
            case HandleKind.MemberReference:
            {
                var reference = md.GetMemberReference((MemberReferenceHandle)handle);
                var name = md.GetString(reference.Name);
                return PersonGetters.Contains(name) && reference.Parent.Kind == HandleKind.TypeReference
                    && TypeName(md, (TypeReferenceHandle)reference.Parent) == UserType ? name : null;
            }
            case HandleKind.MethodDefinition:
            {
                var definition = md.GetMethodDefinition((MethodDefinitionHandle)handle);
                var name = md.GetString(definition.Name);
                var type = md.GetTypeDefinition(definition.GetDeclaringType());
                return PersonGetters.Contains(name) && md.GetString(type.Namespace) + "." + md.GetString(type.Name) == UserType ? name : null;
            }
            default:
                return null;
        }
    }

    private static string TypeName(MetadataReader md, TypeReferenceHandle handle)
    {
        var type = md.GetTypeReference(handle);
        return md.GetString(type.Namespace) + "." + md.GetString(type.Name);
    }

    /// <summary>The declaring type chain and method, e.g. <c>AdminEndpoints+&lt;PersonWithAddressAsync&gt;d__12.MoveNext</c>.</summary>
    private static string MemberName(MetadataReader md, MethodDefinition method)
    {
        var parts = new List<string> { md.GetString(method.Name) };
        for (var type = method.GetDeclaringType(); !type.IsNil; type = md.GetTypeDefinition(type).GetDeclaringType())
            parts.Insert(0, md.GetString(md.GetTypeDefinition(type).Name));
        return string.Join(".", parts);
    }

    /// <summary>The source file (relative to the repository root) and line of the instruction at <paramref name="offset"/>.</summary>
    private static (string File, int Line) SourceOf(MetadataReader pdb, MethodDefinitionHandle method, int offset)
    {
        SequencePoint? best = null;
        foreach (var point in pdb.GetMethodDebugInformation(method.ToDebugInformationHandle()).GetSequencePoints())
            if (!point.IsHidden && point.Offset <= offset)
                best = point;
        if (best is not { } found)
            return ("(no source)", 0);
        var path = pdb.GetString(pdb.GetDocument(found.Document).Name);
        return (Path.GetRelativePath(Root, path).Replace('\\', '/'), found.StartLine);
    }
}
