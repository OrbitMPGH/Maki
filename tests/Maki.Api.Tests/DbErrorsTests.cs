namespace Maki.Api.Tests;
public class DbErrorsTests {
    [Fact] public void Unique_violation_is_recognised_wrapped_and_bare_but_not_other_constraints() {
        using var fixture = new TestDb();
        using var db = fixture.NewContext();
        db.Database.ExecuteSqlRaw("CREATE TABLE T (Id INTEGER PRIMARY KEY, V TEXT NOT NULL UNIQUE)");
        db.Database.ExecuteSqlRaw("INSERT INTO T (Id, V) VALUES (1, 'a')");
        var unique = ThrowsAny<Exception>(() => db.Database.ExecuteSqlRaw("INSERT INTO T (V) VALUES ('a')"));
        var notNull = ThrowsAny<Exception>(() => db.Database.ExecuteSqlRaw("INSERT INTO T (V) VALUES (NULL)"));
        True(DbErrors.IsUniqueViolation(unique));
        True(DbErrors.IsUniqueViolation(new DbUpdateException("x", unique)));
        False(DbErrors.IsUniqueViolation(notNull));
        False(DbErrors.IsUniqueViolation(new DbUpdateException("x", notNull)));
        False(DbErrors.IsUniqueViolation(new InvalidOperationException()));
    }
}
