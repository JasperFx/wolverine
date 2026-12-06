using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using Wolverine.Http;

namespace Quickstart;

public class User
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Email { get; set; } = null!;
    public string Name { get; set; } = null!;
}

// Another in memory stand in, with a couple of users to assign issues to
public class UserRepository
{
    private readonly ConcurrentDictionary<Guid, User> _users = new();

    public UserRepository()
    {
        Store(new User { Name = "Han Solo", Email = "han@example.com" });
        Store(new User { Name = "Leia Organa", Email = "leia@example.com" });
    }

    public void Store(User user)
    {
        _users[user.Id] = user;
    }

    public User Get(Guid id)
    {
        if (_users.TryGetValue(id, out var user))
        {
            return user;
        }

        throw new ArgumentOutOfRangeException(nameof(id), "User does not exist");
    }

    public IReadOnlyList<User> All() => _users.Values.OrderBy(x => x.Name).ToList();
}

public static class UserEndpoints
{
    [WolverineGet("/users")]
    public static IReadOnlyList<User> GetAll(UserRepository users) => users.All();
}
