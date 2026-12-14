using DealerPlatform.Data;
using DealerPlatform.Data.Platform;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Security.People;
using DealerPlatform.Testing;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Platform.Tests.Security;

/// <summary>People data encryption, Task 2: the one writer of people's encrypted names and addresses.</summary>
[Collection("platform")]
public class PeopleWriterTests(PlatformFixture platform)
{
    private SqlServerFixture Sql => platform.Sql;

    private static string Unique(string who) => $"{who}.{Guid.NewGuid().ToString("N")[..10]}@example.com";

    private async Task<Guid> TenantAsync() => (await TestData.SeedTenantAsync(Sql, "Wr " + Guid.NewGuid().ToString("N")[..10])).TenantId;

    private PlatformDbContext As(Guid tenantId) => TenantScope.Create(Sql, tenantId);

    [Fact]
    public async Task A_new_person_has_every_people_column_and_one_key_id()
    {
        using var core = new PeopleCore(Sql);
        var t = await TenantAsync();
        var email = Unique("ada");
        var user = await core.Writer.NewAsync(t, email, "Ada Sample", UserStatus.Invited, default);
        Assert.NotEqual(Guid.Empty, user.Id);
        Assert.Equal((t, email, "Ada Sample", UserStatus.Invited), (user.TenantId, user.Email, user.DisplayName, user.Status));
        Assert.NotNull(user.EncryptionKeyId);
        Assert.Equal(email, await core.Encryptor.DecryptAsync(t, Purposes.PersonEmail, user.Id, new EncryptedValue(user.EmailEncrypted!, user.EncryptionKeyId), default));
        Assert.Equal("Ada Sample", await core.Encryptor.DecryptAsync(t, Purposes.PersonDisplayName, user.Id, new EncryptedValue(user.DisplayNameEncrypted!, user.EncryptionKeyId), default));
        Assert.Equal(await core.Fingerprints.OfAsync(t, email, default), user.EmailFingerprint);
        // Untracked, and saved by the caller.
        await using var db = As(t);
        db.Add(user);
        await db.SaveChangesAsync();
        await using var read = As(t);
        Assert.Equal(new Person(user.Id, "Ada Sample", email, true), await TestPeople.Directory(Sql).PersonOfAsync(read, user.Id, default));
    }

    [Fact]
    public async Task Encrypt_binds_the_values_to_the_person()
    {
        using var core = new PeopleCore(Sql);
        var t = await TenantAsync();
        var (id, other) = (Guid.NewGuid(), Guid.NewGuid());
        var encrypted = await core.Writer.EncryptAsync(t, id, Unique("bea"), "Bea Sample", default);
        await Assert.ThrowsAnyAsync<System.Security.Cryptography.CryptographicException>(() =>
            core.Encryptor.DecryptAsync(t, Purposes.PersonDisplayName, other, new EncryptedValue(encrypted.DisplayNameEncrypted, encrypted.EncryptionKeyId), default));
        await Assert.ThrowsAnyAsync<System.Security.Cryptography.CryptographicException>(() =>
            core.Encryptor.DecryptAsync(t, Purposes.PersonEmail, id, new EncryptedValue(encrypted.DisplayNameEncrypted, encrypted.EncryptionKeyId), default));
        await Assert.ThrowsAsync<ArgumentException>(() => core.Writer.EncryptAsync(t, id, "a\uD800@example.com", "Bea Sample", default));
    }

    [Fact]
    public async Task Rename_keeps_one_key_id_after_a_rotation()
    {
        using var core = new PeopleCore(Sql);
        var t = await TenantAsync();
        var email = Unique("cal");
        var user = await core.Writer.NewAsync(t, email, "Cal Sample", UserStatus.Invited, default);
        await using (var db = As(t))
        {
            db.Add(user);
            await db.SaveChangesAsync();
        }

        var rotated = await core.Store.RotateAsync(t, default);
        Assert.NotEqual(user.EncryptionKeyId, rotated);
        await using (var db = As(t))
        {
            var person = await db.Set<User>().SingleAsync(u => u.Id == user.Id);
            await core.Writer.RenameAsync(db, person, "Cal Renamed", default);
            Assert.Equal(rotated, person.EncryptionKeyId);
            Assert.Equal("Cal Renamed", person.DisplayName);
            await db.SaveChangesAsync();
        }

        await using var read = As(t);
        var saved = await read.Set<User>().AsNoTracking().SingleAsync(u => u.Id == user.Id);
        Assert.Equal((rotated, "Cal Renamed", email), (saved.EncryptionKeyId, saved.DisplayName, saved.Email));
        Assert.Equal(user.EmailFingerprint, saved.EmailFingerprint);
        Assert.Equal(new Person(user.Id, "Cal Renamed", email, true), await core.Directory.PersonOfAsync(read, user.Id, default));
    }

    [Fact]
    public async Task A_rename_is_visible_to_the_same_context()
    {
        using var core = new PeopleCore(Sql);
        var t = await TenantAsync();
        var u = await core.Writer.NewAsync(t, Unique("dee"), "Dee Sample", UserStatus.Invited, default);
        var id = u.Id;
        await using (var db = As(t))
        {
            db.Add(u);
            await db.SaveChangesAsync();
        }

        await using var context = As(t);
        Assert.Equal("Dee Sample", Assert.Single(await core.Directory.AllAsync(context, default)).DisplayName);
        Assert.Equal("Dee Sample", await core.Directory.NameOfAsync(context, id, default));
        var person = await context.Set<User>().SingleAsync(x => x.Id == id);
        await core.Writer.RenameAsync(context, person, "Dee Renamed", default);
        await context.SaveChangesAsync();
        Assert.Equal("Dee Renamed", await core.Directory.NameOfAsync(context, id, default));
        Assert.Equal("Dee Renamed", Assert.Single(await core.Directory.AllAsync(context, default)).DisplayName);
    }

    [Fact]
    public async Task Renaming_to_the_same_name_changes_nothing()
    {
        using var core = new PeopleCore(Sql);
        var t = await TenantAsync();
        var user = await core.Writer.NewAsync(t, Unique("eli"), "Eli Sample", UserStatus.Invited, default);
        await using (var db = As(t))
        {
            db.Add(user);
            await db.SaveChangesAsync();
        }

        await core.Store.RotateAsync(t, default);
        await using var context = As(t);
        var person = await context.Set<User>().SingleAsync(x => x.Id == user.Id);
        await core.Writer.RenameAsync(context, person, "Eli Sample", default);
        context.ChangeTracker.DetectChanges();
        Assert.Equal(EntityState.Unchanged, context.Entry(person).State);
        Assert.Equal(user.EncryptionKeyId, person.EncryptionKeyId);
    }

    [Fact]
    public async Task Renaming_to_the_stored_name_brings_a_drifted_plain_name_back_in_step()
    {
        // Task 2 review m3: a build that knows only the plain column (G0, after a revert) renamed the person; the encrypted name is the
        // older one. Renaming to that older name must not leave the plain column on the drifted value.
        using var core = new PeopleCore(Sql);
        var t = await TenantAsync();
        var user = await core.Writer.NewAsync(t, Unique("dri"), "Dri Stored", UserStatus.Invited, default);
        await using (var db = As(t))
        {
            db.Add(user);
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE platform.[User] SET DisplayName = N'Plain Drifted' WHERE TenantId = {t} AND Id = {user.Id}");
        }

        await using (var context = As(t))
        {
            var person = await context.Set<User>().SingleAsync(x => x.Id == user.Id);
            Assert.Equal("Plain Drifted", person.DisplayName);
            await core.Writer.RenameAsync(context, person, "Dri Stored", default);
            Assert.Equal("Dri Stored", person.DisplayName);
            // Nothing was encrypted again: same ciphertext, same key id.
            Assert.Equal(user.DisplayNameEncrypted, person.DisplayNameEncrypted);
            Assert.Equal(user.EncryptionKeyId, person.EncryptionKeyId);
            await context.SaveChangesAsync();
        }

        await using var read = As(t);
        Assert.Equal("Dri Stored", (await read.Set<User>().AsNoTracking().SingleAsync(x => x.Id == user.Id)).DisplayName);
    }

    [Fact]
    public async Task Renaming_a_person_not_converted_yet_sets_only_the_plain_name()
    {
        using var core = new PeopleCore(Sql);
        var t = await TenantAsync();
        Guid id;
        await using (var db = As(t))
        {
            // Hand-built on purpose: a person not converted yet, which a rename must leave unconverted.
            var plain = new User { TenantId = t, Email = Unique("fay"), DisplayName = "Fay Sample", Status = UserStatus.Invited };
            db.Add(plain);
            await db.SaveChangesAsync();
            id = plain.Id;
        }

        await using (var db = As(t))
        {
            var person = await db.Set<User>().SingleAsync(x => x.Id == id);
            await core.Writer.RenameAsync(db, person, "Fay Renamed", default);
            await db.SaveChangesAsync();
        }

        await using var read = As(t);
        var saved = await read.Set<User>().AsNoTracking().SingleAsync(x => x.Id == id);
        Assert.Equal("Fay Renamed", saved.DisplayName);
        Assert.Null(saved.EmailEncrypted);
        Assert.Null(saved.DisplayNameEncrypted);
        Assert.Null(saved.EncryptionKeyId);
        Assert.Null(saved.EmailFingerprint);
        Assert.Equal(0, await read.Set<TenantFingerprintKey>().CountAsync(k => k.TenantId == t));
    }

    [Fact]
    public async Task A_rename_of_a_person_whose_address_does_not_decrypt_changes_nothing()
    {
        using var core = new PeopleCore(Sql);
        var t = await TenantAsync();
        var user = await core.Writer.NewAsync(t, Unique("gus"), "Gus Sample", UserStatus.Invited, default);
        user.EncryptionKeyId = "dek-20261214000000-00000000";
        await using var db = As(t);
        db.Add(user);
        await db.SaveChangesAsync();
        await Assert.ThrowsAnyAsync<System.Security.Cryptography.CryptographicException>(() => core.Writer.RenameAsync(db, user, "Gus Renamed", default));
        Assert.Equal("Gus Sample", user.DisplayName);
        db.ChangeTracker.DetectChanges();
        Assert.Equal(EntityState.Unchanged, db.Entry(user).State);
    }
}
