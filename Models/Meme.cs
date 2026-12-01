namespace LymdunetteBot.Models;

public struct Meme {
    public string ImageUrl;
    public string? Content;

    Meme(string imageUrl, string? content = null) {
        this.ImageUrl = imageUrl;
        this.Content = content;
    }

    public static Meme MondayMeme() {
        return new Meme("makise_monday.webm");
    }

    public static Meme TuesdayMeme() {
        return new Meme("everybody.webm");
    }

    public static Meme HachimiMichiMambo() {
        return new Meme("hachimi_michi_mambo.webm");
    }

    public static Meme Burnice() {
        return new Meme("burnice.mp4");
    }

    public static Meme September() {
        return new Meme("september.webm");
    }

    public static Meme Advent(string fileName, int day) {
        return new Meme(Path.Combine("advent", fileName), AdventCountdown(day));
    }

    static string AdventCountdown(int day) {
        int daysUntilChristmas = 25 - day;

        return daysUntilChristmas switch {
            <= 0 => "🎄 Joyeux Noël !",
            1 => "🎄 J-1 : joyeux réveillon !",
            _ => $"🎄 J-{daysUntilChristmas} avant Noël !"
        };
    }
}
