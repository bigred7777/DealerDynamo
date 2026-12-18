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
/// people core reads a <c>platform.User</c> name, address or encrypted column, in code or in a LINQ expression tree. (Until Task 7 one ruled
/// exception, <c>AdminEndpoints.PersonWithAddressAsync</c>'s plain fallback, was allowed; Task 7 removed it with the plain properties.)</item>
/// <item>Task 7: <c>User</c> has no <c>Email</c> or <c>DisplayName</c> property any more, and <c>IdentityInvite</c> no <c>Email</c> (reflection).</item>
/// <item>Source, Task 5 review: a people column read by name through EF Core (<c>EF.Property</c>, <c>entry.Property("Email")</c>), SQL in
/// any spelling (letter case, brackets, concatenations, star selects) and the SQL scripts, log templates in every form.</item>
/// </list>
/// Each fact proves that it sees what it looks for (required hits, a planted sample), so none can pass by scanning nothing.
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
        "src/DealerPlatform.Api/Endpoints/OpsEndpoints.cs",
        // People data encryption Task 6: the migrator's backfill and --verify-people read and write the people columns with plain SQL (they
        // must upgrade a database the EF model no longer matches); values are encrypted and decrypted by the people core.
        "src/DealerPlatform.Migrator/PeopleBackfill.cs",
        // People data encryption Task 7 (spec E7): the change log audits a person's address fingerprint and encrypted name under the names
        // Email and DisplayName, as markers. It names the two properties to map them and reads no value.
        "src/DealerPlatform.Data/Auditing/AuditSettings.cs",
    ];

    /// <summary>The getters of <c>platform.User</c> that carry a person's name or address (encrypted; the plain properties are gone since Task 7).</summary>
    private static readonly HashSet<string> PersonGetters = ["get_EmailEncrypted", "get_DisplayNameEncrypted", "get_EncryptionKeyId", "get_EmailFingerprint"];

    private const string UserType = "DealerPlatform.Data.Platform.User";

    /// <summary>Files whose compiled code may read those getters.</summary>
    private static readonly string[] AllowedToRead = ["src/DealerPlatform.Data/Platform/User.cs", "src/DealerPlatform.Security/People/"];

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
            .Where(r => !IsAllowed(r.File, AllowedToRead))
            .Select(r => $"{r.File}:{r.Line} {r.Member} reads User.{r.Getter[4..]}").Distinct().ToList();
        Assert.True(outside.Count == 0, "Read outside the people directory: " + string.Join("; ", outside));

        // Not vacuous: every server assembly is scanned (with its symbols), the directory's own reads are seen, and so is its address lookup,
        // which reads the fingerprint only inside a LINQ expression tree (so expression trees are seen too).
        var expected = Directory.GetFiles(Path.Combine(Root, "src"), "*.csproj", SearchOption.AllDirectories)
            .Select(Path.GetFileNameWithoutExtension).Where(n => n is not ("DealerPlatform.AppHost")).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(expected, assemblies.Select(Path.GetFileNameWithoutExtension).Order(StringComparer.Ordinal).ToList());
        Assert.Contains(reads, r => r.File == "src/DealerPlatform.Security/People/PeopleDirectory.cs" && r.Getter == "get_EmailEncrypted");
        Assert.Contains(reads, r => r.File == "src/DealerPlatform.Security/People/PeopleDirectory.cs"
            && r.Member.Contains(nameof(DealerPlatform.Security.People.PeopleDirectory.FindByAddressAsync), StringComparison.Ordinal) && r.Getter == "get_EmailFingerprint");
    }

    /// <summary>
    /// Final review C M7: the compiled-code fact sees calls and expression trees, not reflection. So no type of the API (an endpoint's answer,
    /// a request, a DTO) may have a member whose type is the <c>User</c> entity or holds it (a list, an array, a dictionary): a serializer would
    /// put its ciphertext, key id and fingerprint into an answer unseen.
    /// </summary>
    [Fact]
    public void No_api_type_carries_the_person_entity()
    {
        var user = typeof(DealerPlatform.Data.Platform.User);
        static bool Holds(Type type, Type entity) =>
            type == entity || (type.IsArray && Holds(type.GetElementType()!, entity))
            || (type.IsGenericType && type.GetGenericArguments().Any(a => Holds(a, entity)));
        var api = typeof(DealerPlatform.Api.Endpoints.OpsEndpoints).Assembly;
        const System.Reflection.BindingFlags Members = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance;
        var carrying = api.GetTypes()
            .Where(t => !t.Name.Contains('<', StringComparison.Ordinal))
            .SelectMany(t => t.GetProperties(Members).Select(p => (Type: t, p.Name, p.PropertyType))
                .Concat(t.GetFields(Members).Select(f => (Type: t, f.Name, PropertyType: f.FieldType))))
            .Where(m => Holds(m.PropertyType, user))
            .Select(m => $"{m.Type.FullName}.{m.Name}").ToList();
        Assert.True(carrying.Count == 0, "API members carrying the User entity: " + string.Join("; ", carrying));
        // Not vacuous: the same test finds a member that holds the entity.
        Assert.True(Holds(typeof(List<DealerPlatform.Data.Platform.User>), user));
        Assert.True(api.GetTypes().Length > 100);
    }

    /// <summary>
    /// People data encryption Task 7: the model of a person has no plain name or address any more (Task 8 dropped the columns too), so no code
    /// can read or write them through EF; nor does an invitation have its plain address.
    /// </summary>
    [Fact]
    public void No_source_file_names_the_removed_plain_properties_of_a_person()
    {
        var user = typeof(DealerPlatform.Data.Platform.User);
        Assert.Null(user.GetProperty("Email"));
        Assert.Null(user.GetProperty("DisplayName"));
        Assert.Null(typeof(DealerPlatform.Identity.IdentityInvite).GetProperty("Email"));
        // Not vacuous: the encrypted ones are found the same way.
        Assert.NotNull(user.GetProperty(nameof(DealerPlatform.Data.Platform.User.EmailEncrypted)));
        Assert.NotNull(typeof(DealerPlatform.Identity.IdentityInvite).GetProperty(nameof(DealerPlatform.Identity.IdentityInvite.EmailFingerprint)));
    }

    /// <summary>
    /// Ruled exceptions to the SQL scan (Task 5 review I1), by file and a piece of the statement: an EF Core <c>FromSql</c> that loads whole
    /// <c>User</c> entities (<c>SELECT *</c>) under a lock. It reads no value itself; what the code then reads from the entities goes through
    /// the getters the compiled-code fact checks.
    /// </summary>
    private static readonly (string File, string Statement)[] AllowedSql =
    [
        ("src/DealerPlatform.Api/Endpoints/Admin/AdminEndpoints.PeopleWrites.cs", "SELECT * FROM platform.[User] WITH (UPDLOCK, ROWLOCK)"),
    ];

    /// <summary>
    /// The scripts allowed to name a person's columns: the V2 invitation, acceptance and dealership creation procedures (fingerprint and
    /// ciphertext only since Task 7; the old 108, 109 and 110 refuse every call and name no column), the step (c) conversion guard (011) and
    /// the invitation fill (012). Every other SQL script under <c>src/**/Sql</c> is scanned.
    /// </summary>
    private static readonly string[] AllowedSqlScripts = ["011_", "012_", "117_", "118_", "119_"];

    [Fact]
    public void No_string_outside_the_people_core_is_SQL_reading_a_persons_name_or_address()
    {
        var hits = SourceFiles().SelectMany(f => SqlNamingPeopleColumns(File.ReadAllText(Path.Combine(Root, f))).Select(h => (File: f, h.Line, h.Text))).ToList();
        var outside = hits
            .Where(h => !IsAllowed(h.File, AllowedToName))
            .Where(h => !AllowedSql.Any(a => a.File == h.File && Squash(h.Text).Contains(Squash(a.Statement), StringComparison.OrdinalIgnoreCase)))
            .Select(h => $"{h.File}:{h.Line}").ToList();
        Assert.True(outside.Count == 0, "SQL naming a person's name or address: " + string.Join("; ", outside));
        // Not vacuous: each ruled exception is still there (else it must leave the list), and the backfill's SQL is seen.
        foreach (var (file, statement) in AllowedSql)
            Assert.Contains(hits, h => h.File == file && Squash(h.Text).Contains(Squash(statement), StringComparison.OrdinalIgnoreCase));
        Assert.Contains(hits, h => h.File == "src/DealerPlatform.Migrator/PeopleBackfill.cs");

        // Not vacuous: every spelling is found, in plain, verbatim, raw and interpolated strings, constant concatenations (also through a
        // constant of the file) and star selects; comments, other tables and counts are not.
        var planted = SqlNamingPeopleColumns("""
            class C
            {
                const string Columns = "u.Email, u.DisplayName";
                const string Table = " FROM platform.[User] AS u";
                string a = "SELECT u.DisplayName FROM platform.[User] AS u";
                string b = @"SELECT Email FROM platform.User";
                string c = $$\"\"\"
                    SELECT u.Email FROM platform.[User] AS u WHERE u.Id = {{1}}
                    \"\"\";
                string d = "select email from [platform].[user]";
                string e = "SELECT u.[DisplayName] FROM [Platform] . [USER] u";
                string f = "SELECT u.Id, u.Email " + "FROM platform.[User] AS u";
                string g = "SELECT " + Columns + Table;
                string h = "SELECT * FROM platform.[User] WITH (UPDLOCK)";
                string i = "SELECT u.* FROM platform.User u JOIN platform.Tenant t ON t.Id = u.TenantId";
                string j = $"SELECT u.EmailEncrypted FROM platform.[User] AS u WHERE u.Id = {1}";
                // SELECT u.Email FROM platform.[User]
                string k = "SELECT u.Status FROM platform.[User] AS u";
                string l = "SELECT COUNT(*) FROM platform.[User] AS u";
                string m = "SELECT r.Email FROM platform.[UserRooftopRole] AS r";
                string n = "SELECT * FROM crm.Customer";
                string o = "SELECT u.Email FROM [User] AS u";
                string p = "SELECT r.Email FROM [UserRooftopRole] AS r";
            }
            """.Replace("\\\"", "\"", StringComparison.Ordinal));
        Assert.Equal(11, planted.Count);

        // The SQL scripts: every script under src/**/Sql but the routines that compare or return plain values (AllowedSqlScripts). A batch
        // counts when it names platform.User and a people column (or a star select). Scripts that create tables are told apart by that same
        // rule: a CREATE TABLE of another table with an Email column, or a foreign key REFERENCES platform.[User] (Id), names no people
        // column of platform.User in the same statement (references are removed before matching, see SqlScriptHits).
        var scripts = Directory.GetFiles(Path.Combine(Root, "src"), "*.sql", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(Root, f).Replace('\\', '/'))
            .Where(f => f.Split('/').Contains("Sql") && !f.Split('/').Any(part => part is "bin" or "obj"))
            .ToList();
        Assert.True(scripts.Count > 40, $"Only {scripts.Count} SQL scripts found.");
        var scanned = scripts.Where(f => !AllowedSqlScripts.Any(a => Path.GetFileName(f).StartsWith(a, StringComparison.Ordinal))).ToList();
        Assert.Equal(scripts.Count - AllowedSqlScripts.Length, scanned.Count);
        var inScripts = scanned.SelectMany(f => SqlScriptHits(File.ReadAllText(Path.Combine(Root, f))).Select(line => $"{f}:{line}")).ToList();
        Assert.True(inScripts.Count == 0, "SQL script naming a person's name or address: " + string.Join("; ", inScripts));
        // Not vacuous: the allowed procedures are hits, and a planted script is caught batch by batch.
        Assert.All(scripts.Where(f => !scanned.Contains(f)),
            f => Assert.NotEmpty(SqlScriptHits(File.ReadAllText(Path.Combine(Root, f)))));
        Assert.Equal([1, 8], SqlScriptHits("""
            CREATE OR ALTER PROCEDURE a AS
            BEGIN
                SELECT u.Email FROM platform.[User] u;
            END
            GO
            CREATE TABLE crm.X (Id int, Email nvarchar(10), UserId uniqueidentifier REFERENCES platform.[User] (Id));
            GO SELECT * FROM [platform].[user]
            """.Replace("GO SELECT", "GO\nSELECT", StringComparison.Ordinal)));
    }

    /// <summary>Statement text with every run of white space as one space (allowed statements are matched this way).</summary>
    private static string Squash(string text) => Regex.Replace(text, @"\s+", " ");

    /// <summary>The first line of each batch (split on GO) of a SQL script that names platform.User with a people column or a star select.</summary>
    private static List<int> SqlScriptHits(string script)
    {
        var hits = new List<int>();
        var lines = script.Replace("\r", "", StringComparison.Ordinal).Split('\n');
        var batch = new System.Text.StringBuilder();
        var first = 1;
        for (var i = 0; i <= lines.Length; i++)
        {
            if (i == lines.Length || Regex.IsMatch(lines[i], @"^\s*GO\s*$", RegexOptions.IgnoreCase))
            {
                var text = References.Replace(StripSqlComments(batch.ToString()), " ");
                if (NamesPeopleSql(text))
                    hits.Add(first);
                batch.Clear();
                first = i + 2;
                continue;
            }

            batch.AppendLine(lines[i]);
        }

        return hits;
    }

    private static readonly Regex References = new(@"REFERENCES\s+\[?platform\]?\s*\.\s*\[?user\]?\s*\([^)]*\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string StripSqlComments(string sql) => Regex.Replace(Regex.Replace(sql, @"/\*.*?\*/", " ", RegexOptions.Singleline), @"--[^\n]*", " ");

    /// <summary>
    /// A placeholder naming a person's address, name or mail domain (Task 5 review m1, final review C M7): <c>{Email}</c>, <c>{@Email}</c>,
    /// <c>{email:l}</c>, <c>{Address}</c>, <c>{RecipientDomain}</c>, <c>{Recipient}</c>, <c>{To}</c>, <c>{Domain}</c>, <c>{Mailbox}</c>,
    /// <c>{DisplayName}</c>, <c>{Name}</c>, in any letter case.
    /// </summary>
    private static readonly Regex ForbiddenPlaceholder = new(@"\{@?(Email|Address|RecipientDomain|Recipient|To|Domain|Mailbox|DisplayName|Name)(:[^}]*)?\}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Templates allowed to use one of those placeholders because it names no dealership person, by file and template text, each with its
    /// reason.
    /// </summary>
    private static readonly (string File, string Template, string Reason)[] AllowedTemplates =
    [
        ("src/DealerPlatform.Crm/Messaging/LoggingEmailProvider.cs",
            "Stub provider accepted {Channel} message to {Recipient} (extra headers: {HeaderNames}) as {ProviderMessageId}.",
            "The development stub for CRM email logs the customer recipient (CRM customer data is a separate project, outside people data encryption); never registered in production."),
        ("src/DealerPlatform.Crm/Messaging/LoggingSmsProvider.cs",
            "Stub provider accepted {Channel} message to {Recipient} as {ProviderMessageId}.",
            "The development stub for CRM SMS logs the customer recipient (CRM customer data is a separate project, outside people data encryption); never registered in production."),
    ];

    [Fact]
    public void No_log_template_names_an_address_or_a_mail_domain()
    {
        var templates = SourceFiles().SelectMany(f => LogTemplates(File.ReadAllText(Path.Combine(Root, f))).Select(t => (File: f, t.Line, t.Text, t.Interpolated))).ToList();
        var naming = templates
            .Where(t => t.Interpolated || ForbiddenPlaceholder.IsMatch(t.Text))
            .Where(t => !AllowedTemplates.Any(a => a.File == t.File && a.Template == t.Text))
            .Select(t => $"{t.File}:{t.Line}{(t.Interpolated ? " (interpolated message)" : "")}").ToList();
        Assert.True(naming.Count == 0, "Log template naming an address, a name or a mail domain: " + string.Join("; ", naming));
        foreach (var (file, template, _) in AllowedTemplates)
            Assert.Contains(templates, t => t.File == file && t.Text == template);

        // Not vacuous: the scan finds the code base's templates, and every planted form is caught (and an innocent one is not).
        Assert.True(templates.Count >= 100, $"Only {templates.Count} log templates found.");
        var planted = LogTemplates("""
            partial class C
            {
                const string Template = "Sent to {Recipient:l} for {DisplayName}.";
                [LoggerMessage(Level = LogLevel.Information, Message = "Sent to {Email}.")]
                static partial void A(ILogger logger, string email);
                [LoggerMessage(LogLevel.Warning, "Domain {RecipientDomain}")]
                static partial void B(ILogger logger, string domain);
                [LoggerMessage(LogLevel.Warning, Template)]
                static partial void E(ILogger logger, string r, string n);
                void D(ILogger logger) => logger.LogInformation("Mailbox {Address}", "x");
                void F(ILogger logger) => logger.LogWarning("Mailbox {@email}", "x");
                void G(ILogger logger) => logger.LogError("Mailbox {Email:l}", "x");
                void H(ILogger logger, string who) => logger.LogInformation($"Invited {who}");
                void I(ILogger logger) => logger.Log(LogLevel.Debug, "Person {name}", "x");
                static readonly Action<ILogger, string, Exception?> J = LoggerMessage.Define<string>(LogLevel.Information, new EventId(1), "Renamed to {DisplayName}");
                void K(ILogger logger) => logger.LogInformation(Template, "x", "y");
                void L(ILogger logger) => logger.LogInformation("Person {UserId} of tenant {TenantId}", 1, 2);
            }
            """);
        Assert.Equal(10, planted.Count(t => t.Interpolated || ForbiddenPlaceholder.IsMatch(t.Text)));
        Assert.Contains(planted, t => t.Text == "Person {UserId} of tenant {TenantId}");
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

    /// <summary>
    /// <c>platform.User</c> in any letter case, with or without brackets and spaces around the dot (not <c>platform.UserRooftopRole</c>); final
    /// review C M7: also the table without its schema after FROM, JOIN, UPDATE or INTO (<c>FROM [User] u</c>).
    /// </summary>
    private static readonly Regex UserTable = new(@"\[?platform\]?\s*\.\s*\[?user\]?(?![\w])|\b(from|join|update|into)\s+\[?user\]?(?![\w.])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex PeopleColumn = new(
        @"(?<![\w])(DisplayName|Email|EmailEncrypted|DisplayNameEncrypted|EncryptionKeyId|EmailFingerprint)(?![\w])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary><c>SELECT *</c> or <c>SELECT alias.*</c> (after TOP or DISTINCT too); <c>COUNT(*)</c> is not a star select.</summary>
    private static readonly Regex StarSelect = new(
        @"\bselect\s+(distinct\s+)?(top\s*\(?\s*[^\s)]+\s*\)?\s+)?((\[?\w+\]?)\s*\.\s*)?\*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool NamesPeopleSql(string text) => UserTable.IsMatch(text) && (PeopleColumn.IsMatch(text) || StarSelect.IsMatch(text));

    /// <summary>
    /// The strings of a C# file that are SQL naming <c>platform.User</c> with a name, address or encrypted people column, or selecting every
    /// column of it: each string literal (plain, verbatim, raw, interpolated) on its own, and each concatenation as one text, with the
    /// file's string constants it names filled in.
    /// </summary>
    private static List<(int Line, string Text)> SqlNamingPeopleColumns(string source)
    {
        var root = Parse(source);
        var constants = new Dictionary<string, SyntaxNode>(StringComparer.Ordinal);
        foreach (var field in root.DescendantNodes().OfType<FieldDeclarationSyntax>().Where(f => f.Modifiers.Any(m => m.IsKind(SyntaxKind.ConstKeyword))))
            foreach (var variable in field.Declaration.Variables)
                if (variable.Initializer is { } initializer)
                    constants[variable.Identifier.ValueText] = initializer.Value;

        var hits = new List<(int, string)>();
        foreach (var node in root.DescendantNodes())
        {
            var unit = node switch
            {
                BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AddExpression } when node.Parent is not BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AddExpression } => true,
                LiteralExpressionSyntax { RawKind: (int)SyntaxKind.StringLiteralExpression } or InterpolatedStringExpressionSyntax
                    when node.Parent is not InterpolatedStringExpressionSyntax && node.Parent is not BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AddExpression } => true,
                _ => false,
            };
            if (!unit)
                continue;
            var text = TextOf(node, constants, 0);
            if (NamesPeopleSql(text))
                hits.Add((LineOf(node), text));
        }

        return hits;
    }

    /// <summary>The string text of an expression: its literals, and the constants of the file it names (resolved a few levels deep).</summary>
    private static string TextOf(SyntaxNode node, Dictionary<string, SyntaxNode> constants, int depth)
    {
        var text = new System.Text.StringBuilder();
        foreach (var part in node.DescendantNodesAndSelf())
        {
            switch (part)
            {
                case LiteralExpressionSyntax { RawKind: (int)SyntaxKind.StringLiteralExpression } literal:
                    text.Append(literal.Token.ValueText);
                    break;
                case InterpolatedStringTextSyntax interpolated:
                    text.Append(interpolated.TextToken.ValueText);
                    break;
                case IdentifierNameSyntax name when depth < 4 && constants.TryGetValue(name.Identifier.ValueText, out var value):
                    text.Append(TextOf(value, constants, depth + 1));
                    break;
            }
        }

        return text.ToString();
    }

    private static readonly HashSet<string> LogMethods =
        ["Log", "LogTrace", "LogDebug", "LogInformation", "LogWarning", "LogError", "LogCritical"];

    /// <summary>
    /// Every log template of a file: the string arguments of <c>[LoggerMessage]</c> attributes, of <c>LoggerMessage.Define</c> and
    /// <c>DefineScope</c>, and of <c>ILogger.Log*</c> calls, a constant of the file standing for its text; an interpolated string passed to a
    /// <c>Log*</c> call is returned as <c>Interpolated</c> (its values go into the message unstructured, whatever they are).
    /// </summary>
    private static List<(int Line, string Text, bool Interpolated)> LogTemplates(string source)
    {
        var root = Parse(source);
        var constants = new Dictionary<string, SyntaxNode>(StringComparer.Ordinal);
        foreach (var field in root.DescendantNodes().OfType<FieldDeclarationSyntax>().Where(f => f.Modifiers.Any(m => m.IsKind(SyntaxKind.ConstKeyword))))
            foreach (var variable in field.Declaration.Variables)
                if (variable.Initializer is { } initializer)
                    constants[variable.Identifier.ValueText] = initializer.Value;

        var found = new List<(int, string, bool)>();
        void Add(ExpressionSyntax expression, bool logCall)
        {
            switch (expression)
            {
                case LiteralExpressionSyntax { RawKind: (int)SyntaxKind.StringLiteralExpression } literal:
                    found.Add((LineOf(literal), literal.Token.ValueText, false));
                    break;
                case IdentifierNameSyntax name when constants.ContainsKey(name.Identifier.ValueText):
                case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AddExpression }:
                    found.Add((LineOf(expression), TextOf(expression, constants, 0), false));
                    break;
                case InterpolatedStringExpressionSyntax interpolated when logCall:
                    found.Add((LineOf(interpolated), interpolated.ToString(), true));
                    break;
            }
        }

        foreach (var attribute in root.DescendantNodes().OfType<AttributeSyntax>())
        {
            var name = attribute.Name.ToString();
            if (name is not ("LoggerMessage" or "LoggerMessageAttribute") && !name.EndsWith(".LoggerMessage", StringComparison.Ordinal))
                continue;
            foreach (var argument in attribute.ArgumentList?.Arguments ?? default)
                Add(argument.Expression, false);
        }

        foreach (var call in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (call.Expression is not MemberAccessExpressionSyntax member)
                continue;
            var method = member.Name.Identifier.ValueText;
            var define = method is "Define" or "DefineScope" && member.Expression.ToString() is "LoggerMessage" or "Microsoft.Extensions.Logging.LoggerMessage";
            if (!define && !LogMethods.Contains(method))
                continue;
            foreach (var argument in call.ArgumentList.Arguments)
                Add(argument.Expression, !define);
        }

        return found;
    }

    // ---------------------------------------------------------------- EF Core properties by name

    [Fact]
    public void No_people_column_is_read_by_name_through_EF_Core_outside_the_people_core()
    {
        var hits = SourceFiles().SelectMany(f => PropertiesByName(File.ReadAllText(Path.Combine(Root, f))).Select(h => (File: f, h.Line, h.Name))).ToList();
        var outside = hits.Where(h => !IsAllowed(h.File, AllowedToRead)).Select(h => $"{h.File}:{h.Line} {h.Name}").ToList();
        Assert.True(outside.Count == 0, "A people column read by name: " + string.Join("; ", outside));

        // Not vacuous: entry.Property("..."), EF.Property<T>(x, "..."), Property<T>("...") in a model builder and a constant name are found;
        // another column and another argument position are not.
        var planted = PropertiesByName("""
            class C
            {
                const string Column = "DisplayNameEncrypted";
                void A(EntityEntry e) => e.Property("Email").CurrentValue = null;
                object B(IQueryable<User> q) => q.Select(u => EF.Property<string>(u, "DisplayName"));
                void D(ModelBuilder b) => b.Entity("platform.User").Property<byte[]>("EmailFingerprint");
                void E(EntityEntry e) => e.Property(Column).IsModified = true;
                void F(EntityEntry e) => e.Property("Status").CurrentValue = null;
                object G(IQueryable<User> q) => q.Select(u => EF.Property<string>(u, "EncryptionKeyId"));
            }
            """);
        Assert.Equal(["Email", "DisplayName", "EmailFingerprint", "DisplayNameEncrypted", "EncryptionKeyId"], planted.Select(p => p.Name));
    }

    private static readonly HashSet<string> PeopleColumnNames =
        new(["Email", "DisplayName", "EmailEncrypted", "DisplayNameEncrypted", "EncryptionKeyId", "EmailFingerprint"], StringComparer.OrdinalIgnoreCase);

    /// <summary>Calls of <c>Property</c> (an entry's, a builder's or <c>EF.Property</c>) whose name argument (a string or a constant of the file) is a people column.</summary>
    private static List<(int Line, string Name)> PropertiesByName(string source)
    {
        var root = Parse(source);
        var constants = new Dictionary<string, SyntaxNode>(StringComparer.Ordinal);
        foreach (var field in root.DescendantNodes().OfType<FieldDeclarationSyntax>().Where(f => f.Modifiers.Any(m => m.IsKind(SyntaxKind.ConstKeyword))))
            foreach (var variable in field.Declaration.Variables)
                if (variable.Initializer is { } initializer)
                    constants[variable.Identifier.ValueText] = initializer.Value;

        var hits = new List<(int, string)>();
        foreach (var call in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var name = call.Expression switch
            {
                MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
                SimpleNameSyntax simple => simple.Identifier.ValueText,
                _ => null,
            };
            if (name != "Property")
                continue;
            foreach (var argument in call.ArgumentList.Arguments)
            {
                if (argument.Expression is not (LiteralExpressionSyntax { RawKind: (int)SyntaxKind.StringLiteralExpression } or IdentifierNameSyntax))
                    continue;
                if (argument.Expression is IdentifierNameSyntax id && !constants.ContainsKey(id.Identifier.ValueText))
                    continue;
                var text = TextOf(argument.Expression, constants, 0);
                if (PeopleColumnNames.Contains(text))
                    hits.Add((LineOf(call), text));
            }
        }

        return hits;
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
