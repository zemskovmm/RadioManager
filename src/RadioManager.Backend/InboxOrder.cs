namespace RadioManager.Backend;

internal static class InboxOrder
{
    internal static void Validate(IEnumerable<Guid> current, Guid[] expected, Guid[] requested)
    {
        if (!current.SequenceEqual(expected) || expected.Length != requested.Length || !expected.ToHashSet().SetEquals(requested))
            throw new EditorialConflictException();
    }
}