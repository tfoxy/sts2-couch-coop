// Shared assert-or-throw helpers for the custom Exe test runners (no xunit / dotnet test). A suite imports the
// flavour whose exception type it used to throw, so its `Assert(...)` / `Expect(...)` call sites stay as they were:
//   using static TestAssert.InvalidOperation;   // throws InvalidOperationException(message)
//   using static TestAssert.BaseException;      // throws Exception(message)
// The message is passed through unchanged. A suite whose copy adds a prefix, counts assertions or throws something
// else keeps its own copy; only behaviour-identical copies use these.
internal static class TestAssert
{
    internal static class InvalidOperation
    {
        public static void Assert(bool condition, string message)
        {
            if (!condition)
            {
                throw new InvalidOperationException(message);
            }
        }

        public static void Expect(bool condition, string message) => Assert(condition, message);
    }

    internal static class BaseException
    {
        public static void Assert(bool condition, string message)
        {
            if (!condition)
            {
                throw new Exception(message);
            }
        }

        public static void Expect(bool condition, string message) => Assert(condition, message);
    }
}
