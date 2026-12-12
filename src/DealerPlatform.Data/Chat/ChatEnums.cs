namespace DealerPlatform.Data.Chat;

/// <summary>What a chat thread is: the dealership's one support conversation, or a one-to-one conversation between two of its users.</summary>
public enum ChatThreadKind
{
    Support,
    Direct,
}

/// <summary>Who sent a chat message: a user of the dealership, or DealerDynamo staff (support threads only).</summary>
public enum ChatSenderKind
{
    User,
    Staff,
}
