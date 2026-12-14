namespace DealerPlatform.Security.People;

/// <summary>
/// A dealership person as the app shows them, decrypted by <see cref="PeopleDirectory"/> (the only reader that decrypts).
/// <see cref="Readable"/> is false when the stored values do not decrypt (unknown key id, altered bytes, a row copied to another dealership
/// or another person): <see cref="DisplayName"/> is then <see cref="PeopleDirectory.UnavailableName"/> and <see cref="Email"/> is empty.
/// A caller that needs the address of an unreadable person treats the email as not sent; text sent to a customer never contains
/// <see cref="PeopleDirectory.UnavailableName"/> (an unreadable sender is treated as no sender).
/// </summary>
public sealed record Person(Guid Id, string DisplayName, string Email, bool Readable);

/// <summary>
/// A person's address and name under the dealership's data key (one key id for both, bound to tenant, column and the person's id) and
/// the fingerprint of the normalised address. Produced by <see cref="PeopleWriter.EncryptAsync"/>.
/// </summary>
public sealed record EncryptedPerson(byte[] EmailEncrypted, byte[] DisplayNameEncrypted, string EncryptionKeyId, byte[] EmailFingerprint);
