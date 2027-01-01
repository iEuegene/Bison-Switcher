using Kright.Services;
using Xunit;

namespace Kright.Tests;

public class LineJoinerTests
{
    private static string Join(string s) => LineJoiner.Join(s, w => WordRanks.Embedded.Rank("uk", w));

    [Theory]
    // One paragraph.
    [InlineData("Сайт втратив трафік після\nоновлення, тому ми перевірили\nвсі сторінки.", "Сайт втратив трафік після оновлення, тому ми перевірили всі сторінки.")]
    // A capital letter in the middle of a sentence is not a new paragraph.
    [InlineData("Після оновлення пошуку від\nGoogle трафік сайту впав на\nтретину.", "Після оновлення пошуку від Google трафік сайту впав на третину.")]
    // A short last line ends the paragraph.
    [InlineData("Сайт втратив трафік після оновлення.\nМи перевірили.\nДалі йде другий абзац звіту про це.", "Сайт втратив трафік після оновлення. Ми перевірили.\nДалі йде другий абзац звіту про це.")]
    // A heading.
    [InlineData("Висновки\nСайт втратив трафік після оновлення,\nтому ми перевірили всі сторінки сайту.", "Висновки\nСайт втратив трафік після оновлення, тому ми перевірили всі сторінки сайту.")]
    // Blank lines stay, but only one.
    [InlineData("Перший абзац\nтут.\n\n\nДругий абзац\nтам.", "Перший абзац тут.\n\nДругий абзац там.")]
    // Cut words, and a hyphen of the word's own.
    [InlineData("Це пере-\nвірка тексту", "Це перевірка тексту")]
    [InlineData("Це пере\u00AD\nвірка тексту", "Це перевірка тексту")]
    [InlineData("Це будь-\nякий текст", "Це будь-який текст")]
    [InlineData("І по-\nперше, це бізнес-\nплан", "І по-перше, це бізнес-план")]
    // Lists, and a dash inside a sentence.
    [InlineData("Що зробити:\n• оновити тексти\nна сторінках\n• додати фото", "Що зробити:\n• оновити тексти на сторінках\n• додати фото")]
    [InlineData("План робіт:\n1. Тексти\n2. Фото", "План робіт:\n1. Тексти\n2. Фото")]
    [InlineData("Контент\n– це головне для сайту", "Контент – це головне для сайту")]
    [InlineData("Список справ\n— купити хліб\n— помити авто", "Список справ\n— купити хліб\n— помити авто")]
    [InlineData("1.1. Виконавець зобов'язується виконати роботи в строк.\n1.2. Замовник оплачує роботи протягом п'яти днів.", "1.1. Виконавець зобов'язується виконати роботи в строк.\n1.2. Замовник оплачує роботи протягом п'яти днів.")]
    [InlineData("2.1 Замовник оплачує\nроботи вчасно.\n2.2 Виконавець здає", "2.1 Замовник оплачує роботи вчасно.\n2.2 Виконавець здає")]
    [InlineData("Оновили програму до версії\n1.2 і перевірили роботу", "Оновили програму до версії 1.2 і перевірили роботу")]
    // Links.
    [InlineData("Дивіться https://example.com/news/my-custom-\narticle-slug-2026 тут", "Дивіться https://example.com/news/my-custom-article-slug-2026 тут")]
    [InlineData("Дивіться https://example.com/news/\narticle тут", "Дивіться https://example.com/news/article тут")]
    // Tables.
    [InlineData("Товар     Ціна\nЧайник     500", "Товар     Ціна\nЧайник     500")]
    [InlineData("запит\t100\nінший\t200", "запит\t100\nінший\t200")]
    [InlineData("один рядок", "один рядок")]
    [InlineData("рядок\r\nдалі\r\n", "рядок далі\r\n")]
    public void Joins(string text, string expected) => Assert.Equal(expected, Join(text));
}
