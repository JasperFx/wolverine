namespace Wolverine.Bobcat.EventModel.Tests.Clinic;

// For Bug_6672_scaffold_gaps (Wolverine 7.2 release rehearsal, round 2): the ShoppingCart model's shape, renamed

// A basket an article is put in, once the stock system says the article is in stock
public record PutInBasket(Guid BasketId, Guid ItemId, Guid ArticleId, decimal Price);
public record BasketCreated(Guid BasketId);
public record ItemPutInBasket(Guid BasketId, Guid ItemId, Guid ArticleId, decimal Price);
public record CheckOutBasket(Guid BasketId);
public record BasketCheckedOut(Guid BasketId);

public class Basket
{
    public Guid Id { get; set; }
}

// What the stock system reports about an article, recorded on the article's own stream
public record ExternalArticleStocked(Guid ArticleId, int Stock);
public record ArticleStocked(Guid ArticleId, int Stock);
public record ExternalArticleRepriced(Guid ArticleId, decimal Price);
public record ArticleRepriced(Guid ArticleId, decimal Price);

public class Article
{
    public Guid Id { get; set; }
}

public class ArticleStock
{
    public Guid Id { get; set; }
    public int Stock { get; set; }
}

// Automations: a repriced article's items are retired from every open basket; a checked-out basket is sent on
public record RetireItem(Guid BasketId, Guid ArticleId);
public record ItemRetired(Guid BasketId, Guid ItemId);

public class BasketsWithArticles
{
    public Guid Id { get; set; }
}

public record SendBasket(Guid BasketId);
public record BasketSent(Guid BasketId);

public class CheckedOutBasket
{
    public Guid Id { get; set; }
}
