using Microsoft.EntityFrameworkCore.Design;

namespace Maki.Data;

public class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<MakiDbContext> {
    public MakiDbContext CreateDbContext(string[] args) {
        var options = new DbContextOptionsBuilder<MakiDbContext>().UseSqlite("Data Source=design-time.db").Options;
        return new MakiDbContext(options);
    }
}
