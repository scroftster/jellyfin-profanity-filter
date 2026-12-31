namespace Jellyfin.Plugin.ProfanityFilter.Configuration;

/// <summary>
/// The playback action a user wants when profanity is detected.
/// </summary>
public enum ProfanityFilterState
{
    /// <summary>No filtering.</summary>
    Off,

    /// <summary>Pause until the filtered cue ends.</summary>
    Mute,

    /// <summary>Mute the audio track until the filtered cue ends.</summary>
    Bleep,

    /// <summary>Seek past the filtered cue.</summary>
    Skip
}

/// <summary>
/// How subtitle text should be handled for the user.
/// </summary>
public enum SubtitleFilterState
{
    /// <summary>Leave subtitle text unchanged.</summary>
    Off,

    /// <summary>Replace filtered words with asterisks.</summary>
    Obfuscate,

    /// <summary>Remove filtered words from subtitle text.</summary>
    Remove
}

/// <summary>
/// Per-user profanity filter settings.
/// </summary>
public sealed class UserSettings
{
    /// <summary>Gets the default word list shown to new users.</summary>
    public static string DefaultWords { get; } = string.Join(
        '\n',
        "fuck",
        "fucked",
        "fucker",
        "fuckers",
        "fuckin",
        "fucking",
        "motherfucker",
        "motherfuckers",
        "motherfucking",
        "f#ck",
        "f*ck",
        "f_ck",
        "shit",
        "shits",
        "shitted",
        "shitting",
        "shitty",
        "bullshit",
        "bullshitting",
        "dogshit",
        "horseshit",
        "sh*t",
        "s#it",
        "bitch",
        "bitches",
        "bitching",
        "bi*tch",
        "b*tch",
        "asshole",
        "assholes",
        "a$$hole",
        "a#shole",
        "dumbass",
        "jackass",
        "smartass",
        "damn",
        "damned",
        "damnit",
        "damn it",
        "d@mn",
        "d##n",
        "god damn",
        "goddamn",
        "goddamnit",
        "goddamned",
        "goddammit",
        "g#d d@mn",
        "g#d d##n",
        "god d@mn",
        "god d##n",
        "hell",
        "h3ll",
        "crap",
        "crappy",
        "cr*p",
        "c*r@p",
        "bastard",
        "bastards",
        "piss",
        "pissed",
        "pissing");

    /// <summary>
    /// Initializes a new instance of the <see cref="UserSettings"/> class.
    /// </summary>
    public UserSettings()
    {
        FilterState = ProfanityFilterState.Mute;
        SubtitleFilterState = SubtitleFilterState.Obfuscate;
        CustomWords = string.Empty;
    }

    /// <summary>Gets or sets the playback action.</summary>
    public ProfanityFilterState FilterState { get; set; }

    /// <summary>Gets or sets the subtitle text handling.</summary>
    public SubtitleFilterState SubtitleFilterState { get; set; }

    /// <summary>Gets or sets the user's words, one per line or comma separated.</summary>
    public string CustomWords { get; set; } = string.Empty;
}
