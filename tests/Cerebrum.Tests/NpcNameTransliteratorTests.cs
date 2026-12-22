using Cerebrum.Core.Localization;
using Xunit;

namespace Cerebrum.Tests;

public sealed class NpcNameTransliteratorTests
{
    [Theory]
    [InlineData("Drogomira", "Дрогомира")]
    [InlineData("Rajner", "Райнер")]
    [InlineData("Budziboj", "Будзибой")]
    [InlineData("Chociemir", "Хоцимир")]
    [InlineData("Stoislawa", "Стоислава")]
    [InlineData("Chwalimira", "Хвалимира")]
    [InlineData("Derwan", "Дерван")]
    public void ToCyrillicIfRussian_TransliteratesMedievalDynastyNames(string latinName, string expectedCyrillic)
    {
        string result = NpcNameTransliterator.ToCyrillicIfRussian(latinName, "ru");
        Assert.Equal(expectedCyrillic, result);
    }

    [Fact]
    public void ToCyrillicIfRussian_LeavesEnglishLocaleAndExistingCyrillicUntouched()
    {
        Assert.Equal("Drogomira", NpcNameTransliterator.ToCyrillicIfRussian("Drogomira", "en"));
        Assert.Equal("Радогост", NpcNameTransliterator.ToCyrillicIfRussian("Радогост", "ru"));
        Assert.Equal(string.Empty, NpcNameTransliterator.ToCyrillicIfRussian("", "ru"));
        Assert.Equal(string.Empty, NpcNameTransliterator.ToCyrillicIfRussian(null, "ru"));
    }

    [Fact]
    public void ToCyrillicIfRussian_HandlesPolishDigraphsAndDiacritics()
    {
        string sz = NpcNameTransliterator.ToCyrillicIfRussian("Szymon", "ru");
        Assert.StartsWith("Ш", sz);
        Assert.DoesNotMatch("[A-Za-z]", sz);

        string cz = NpcNameTransliterator.ToCyrillicIfRussian("Czeslaw", "ru");
        Assert.StartsWith("Ч", cz);
        Assert.DoesNotMatch("[A-Za-z]", cz);
    }
}
