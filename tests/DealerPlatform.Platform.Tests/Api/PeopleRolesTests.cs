using DealerPlatform.Api.Endpoints.Admin;
using DealerPlatform.Data.Seed;

namespace DealerPlatform.Platform.Tests.Api;

/// <summary>User management Task 2 (U2): one plain sentence per assignable role, keyed by template code, in one table in code.</summary>
public sealed class PeopleRolesTests
{
    [Fact]
    public void Every_assignable_template_has_one_description_and_group_admin_has_none()
    {
        var assignable = ReferenceData.RoleTemplates.Select(t => t.Code).Where(c => c != PeopleRoles.GroupAdminTemplate).ToArray();
        Assert.Equal(9, assignable.Length);
        Assert.Equal(assignable.Order(StringComparer.Ordinal), PeopleRoles.Descriptions.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(assignable, PeopleRoles.Assignable);
        Assert.Contains(ReferenceData.RoleTemplates, t => t.Code == PeopleRoles.GroupAdminTemplate);
    }

    [Fact]
    public void Descriptions_are_single_plain_sentences()
    {
        Assert.All(PeopleRoles.Descriptions.Values, text =>
        {
            Assert.EndsWith(".", text, StringComparison.Ordinal);
            Assert.Equal(1, text.Count(c => c == '.'));
            Assert.DoesNotContain('\u2014', text); // no em dash
            Assert.DoesNotContain('\u2013', text);
            Assert.InRange(text.Length, 20, 100);
        });
    }
}
