namespace Mail.Places;

/// <summary>The heading a mail stands under in a list by date: today, yesterday, this week (the six days before today count as "this week" with it) or older, in the person's time zone. A mail dated ahead counts as today.</summary>
public static class DayGroup
{
    public const string Today = "mail.day.today", Yesterday = "mail.day.yesterday", Week = "mail.day.week", Older = "mail.day.older";

    public static string Key(DateTimeOffset at, DateTimeOffset now, TimeZoneInfo zone)
    {
        var days = (TimeZoneInfo.ConvertTime(now, zone).Date - TimeZoneInfo.ConvertTime(at, zone).Date).Days;
        return days <= 0 ? Today : days == 1 ? Yesterday : days < 7 ? Week : Older;
    }
}
