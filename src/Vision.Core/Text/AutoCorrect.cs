using System.Text;

namespace Vision.Core;

// MARK: - Fixing spelling and grammar in what the user typed
//
// A prompt is usually half English and half commands: paths, flags, environment variables, URLs, snippets in backticks.
// A corrector that "fixes" any of that is worse than none, so the rules here only ever touch a run of plain prose words.
// Anything that looks like code is copied through untouched, character for character:
//
//   `inline code`     ```fenced blocks```     https://urls     me@example.com
//   C:\paths, /unix/ones     --flags, /switches     ALL_CAPS     camelCase, snake_case, has-a-digit
//
// What it fixes, in one pass:
//   · a word in the built-in misspelling list (teh → the, recieve → receive, …)
//   · a contraction missing its apostrophe (dont → don't, cant → can't, …)
//   · the same word twice in a row ("the the")
//   · a lone "i" as the pronoun ("i need" → "I need")
//   · a double space between words, and a space before , . ; : ! ?
//
// It deliberately does NOT re-capitalise the start of a sentence: a prompt very often begins with a command
// ("terraform apply", "dotnet build"), and capitalising it would break it. The user's own capitalisation is kept.
//
// It is deliberately small and predictable: no model call, no dictionary download, no network. The user can turn it off
// (Settings › General › "Fix spelling and grammar in my prompts").

/// <summary>One change auto-correct made: the text it replaced, what it became, and where in the result it landed.</summary>
public sealed record AutoCorrectFix(string From, string To, int Index);

/// <summary>The outcome of correcting a prompt.</summary>
public sealed record AutoCorrectResult(string Text, IReadOnlyList<AutoCorrectFix> Fixes)
{
    /// <summary>Whether anything at all changed.</summary>
    public bool Changed => Fixes.Count > 0;

    /// <summary>A one-line account of what changed, for the notice under the composer.</summary>
    public string Summary() => Fixes.Count switch
    {
        0 => "",
        1 => $"Fixed {Quote(Fixes[0].From)} → {Quote(Fixes[0].To)}",
        _ => $"Fixed {Fixes.Count} things: " +
             string.Join(", ", Fixes.Take(3).Select(f => $"{Quote(f.From)} → {Quote(f.To)}")) +
             (Fixes.Count > 3 ? $" and {Fixes.Count - 3} more" : ""),
    };

    private static string Quote(string text) => $"\u201c{text}\u201d";
}

public static class AutoCorrect
{
    /// <summary>Corrects <paramref name="text"/>, returning it unchanged when nothing needed fixing.</summary>
    public static AutoCorrectResult Apply(string? text)
    {
        if (string.IsNullOrEmpty(text)) return new AutoCorrectResult(text ?? "", []);
        var fixes = new List<AutoCorrectFix>();
        var corrected = Rewrite(text, fixes);
        // Nothing changed: hand back the very same text, so callers can skip the work.
        return string.Equals(corrected, text, StringComparison.Ordinal)
            ? new AutoCorrectResult(text, [])
            : new AutoCorrectResult(corrected, fixes);
    }

    /// <summary>Corrects the text and reports only the result.</summary>
    public static string Correct(string? text) => Apply(text).Text;

    // MARK: - The pass

    private static string Rewrite(string text, List<AutoCorrectFix> fixes)
    {
        var output = new StringBuilder(text.Length + 16);
        var index = 0;
        // The last word written, so "the the" is caught without a second scan.
        var lastWord = "";

        while (index < text.Length)
        {
            // A protected run (a fence, a code span, a URL, a path, a flag) is copied through exactly.
            if (ProtectedLength(text, index) is { } span && span > 0)
            {
                output.Append(text, index, span);
                lastWord = "";
                index += span;
                continue;
            }

            var c = text[index];

            if (char.IsLetter(c))
            {
                var start = index;
                while (index < text.Length && IsWordChar(text, index)) index++;
                var word = text[start..index];
                var replacement = Pick(word, lastWord);
                if (replacement is not null)
                {
                    fixes.Add(new AutoCorrectFix(word, replacement, output.Length));
                    output.Append(replacement);
                    lastWord = replacement;
                    // Removing a repeated word ("the the build") must not leave a double space behind.
                    if (replacement.Length == 0 && index < text.Length && text[index] == ' ')
                        index++;
                }
                else
                {
                    output.Append(word);
                    lastWord = word;
                }
                continue;
            }

            // A run of two or more spaces between words becomes one (indentation and alignment are left alone).
            if (c == ' ' && index + 1 < text.Length && text[index + 1] == ' ' && IsBetweenWords(text, index))
            {
                var run = index;
                while (run < text.Length && text[run] == ' ') run++;
                fixes.Add(new AutoCorrectFix($"{run - index} spaces", "one space", output.Length));
                output.Append(' ');
                index = run;
                continue;
            }

            // A space before punctuation ("hello ,", "done .") is dropped; the punctuation follows on its own.
            if (c == ' ' && index + 1 < text.Length && text[index + 1] is ',' or '.' or ';' or ':' or '!' or '?'
                && index > 0 && !char.IsWhiteSpace(text[index - 1]) && IsBetweenWords(text, index))
            {
                fixes.Add(new AutoCorrectFix($"a space before \"{text[index + 1]}\"", "no space", output.Length));
                index++;
                continue;
            }

            output.Append(c);
            // A full stop, or a new line, breaks the "same word twice" run.
            if (c is '\n' or '.' or '!' or '?' or ',' or ';' or ':') lastWord = "";

            index++;
        }

        return output.ToString();
    }

    /// <summary>The replacement for a word, or null when it is already right.</summary>
    private static string? Pick(string word, string lastWord)
    {
        // A word written in capitals is an acronym or emphasis: leave it alone.
        if (word.Length > 1 && word.All(char.IsUpper)) return null;
        // An identifier inside prose (getUserName, retry_count, v2) is not a misspelling.
        if (HasIdentifierShape(word)) return null;

        var lower = word.ToLowerInvariant();

        // "the the": the same word twice in a row is nearly always a slip.
        if (word.Length > 2 && lastWord.Length > 0 && string.Equals(lastWord, word, StringComparison.OrdinalIgnoreCase)
            && !Repeatable.Contains(lower))
            return "";

        // A lone "i" is the pronoun.
        if (word == "i") return "I";

        return Misspellings.TryGetValue(lower, out var fixedWord) ? MatchCase(word, fixedWord) : null;
    }

    /// <summary>Give the corrected word the capitalisation the user used (The / the / THE).</summary>
    private static string MatchCase(string original, string replacement)
    {
        if (original.Length == 0 || replacement.Length == 0) return replacement;
        if (original.All(char.IsUpper) && original.Length > 1) return replacement.ToUpperInvariant();
        if (char.IsUpper(original[0]) && (original.Length == 1 || !char.IsUpper(original[1])))
            return char.ToUpperInvariant(replacement[0]) + replacement[1..];
        return replacement;
    }

    // MARK: - What must never be rewritten

    /// <summary>The length of a run that must be copied verbatim, or 0 when this character starts ordinary prose.</summary>
    private static int? ProtectedLength(string text, int index)
    {
        var c = text[index];

        // A fenced code block: ``` … ``` (or ~~~), to its closing fence or the end of the text.
        if (c is '`' or '~' && index + 2 < text.Length && text[index + 1] == c && text[index + 2] == c)
        {
            var fence = new string(c, 3);
            var close = text.IndexOf(fence, index + 3, StringComparison.Ordinal);
            return (close < 0 ? text.Length : close + 3) - index;
        }

        // An inline code span: `…` up to the next backtick on the same line.
        if (c == '`')
        {
            var close = text.IndexOf('`', index + 1);
            var newline = text.IndexOf('\n', index + 1);
            if (close > index && (newline < 0 || close < newline)) return close - index + 1;
            return 1; // an unmatched backtick stands alone
        }

        // A URL.
        if (text.AsSpan(index).StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || text.AsSpan(index).StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return TokenLength(text, index, stopAt: "\"'>)]");

        // A path token: starts with / or \ and has no spaces.
        if (c is '/' or '\\')
        {
            var length = TokenLength(text, index, stopAt: "\"'>):,");
            return length > 1 && text.AsSpan(index, length).ContainsAny('/', '\\') ? length : 0;
        }

        // A flag or switch: --long-flag, -v, /silent.
        if (c == '-' && index + 1 < text.Length && (char.IsLetter(text[index + 1]) || text[index + 1] == '-'))
            return TokenLength(text, index, stopAt: "\"'>),;");
        if (c == '/' && index + 1 < text.Length && char.IsLetter(text[index + 1]))
        {
            var length = TokenLength(text, index, stopAt: "\"'>),;");
            // A lone "/word" is more often prose than a switch; only take it when it has no spaces and is short.
            return length <= 24 ? length : 0;
        }

        // An e-mail address, or any token with an @ in it (someone@host, @channel).
        if (c == '@' || char.IsLetterOrDigit(c))
        {
            var length = TokenLength(text, index, stopAt: "\"'>),;");
            if (length > 1 && text.AsSpan(index, length).Contains('@')) return length;
        }

        return 0;
    }

    /// <summary>The length of a run without whitespace, stopping early at any of <paramref name="stopAt"/>.</summary>
    private static int TokenLength(string text, int index, string stopAt)
    {
        var end = index;
        while (end < text.Length && !char.IsWhiteSpace(text[end]) && !stopAt.Contains(text[end])) end++;
        return end - index;
    }

    private static bool IsWordChar(string text, int index)
    {
        var c = text[index];
        if (char.IsLetterOrDigit(c) || c is '\'' or '\u2019') return true;
        // A hyphen or underscore only inside a word with letters or digits on both sides (get_user, well-known).
        if (c is '-' or '_')
            return index > 0 && index + 1 < text.Length
                && char.IsLetterOrDigit(text[index - 1]) && char.IsLetterOrDigit(text[index + 1]);
        return false;
    }

    /// <summary>A run of spaces counts only between words — never as indentation or column alignment.</summary>
    private static bool IsBetweenWords(string text, int index)
    {
        var before = index - 1;
        while (before >= 0 && text[before] == ' ') before--;
        if (before < 0 || text[before] is '\n' or '\t') return false;
        var after = index;
        while (after < text.Length && text[after] == ' ') after++;
        return after < text.Length && text[after] is not ('\n' or '\t');
    }

    /// <summary>Whether a word looks like an identifier rather than English prose.</summary>
    private static bool HasIdentifierShape(string word) =>
        word.Any(char.IsDigit) || word.Contains('_')
        || word.Contains('-') || word.Contains('.')
        // camelCase or PascalCase: an uppercase letter after the first.
        || word.Skip(1).Any(char.IsUpper);

    // MARK: - The words it knows

    /// <summary>Words that legitimately repeat in a sentence ("had had", "that that").</summary>
    private static readonly HashSet<string> Repeatable = new(StringComparer.Ordinal)
    {
        "had", "that", "no", "little", "many", "very", "long", "well", "sure", "yes", "too", "on", "off", "out",
    };

    /// <summary>The misspellings it fixes, lower-case, as "wrong=right". Only unambiguous slips — never a real word, so a
    /// correct sentence is never changed into a wrong one.</summary>
    private static readonly Dictionary<string, string> Misspellings = Build(
        // The commonest slips
        "teh=the", "hte=the", "adn=and", "nad=and", "tihs=this", "thsi=this", "waht=what", "whit=with", "wiht=with",
        "whta=what", "thier=their", "hteir=their", "recieve=receive", "recieved=received", "recieving=receiving",
        "seperate=separate", "seperated=separated", "seperator=separator", "occured=occurred", "occuring=occurring",
        "untill=until", "wether=whether", "definately=definitely", "definatly=definitely", "neccessary=necessary",
        "necessery=necessary", "accomodate=accommodate", "acheive=achieve", "beleive=believe", "belive=believe",
        "existance=existence", "persistant=persistent", "reccomend=recommend", "recomend=recommend",
        "recomended=recommended", "refered=referred", "begining=beginning", "comming=coming", "writting=writing",
        "runing=running", "basicly=basically", "actualy=actually", "realy=really", "finaly=finally",
        "usualy=usually", "probly=probably", "defintely=definitely", "similiar=similar", "similiar=similar",
        "enviroment=environment", "enviornment=environment", "paramter=parameter", "paramters=parameters",
        "arguement=argument", "arguements=arguments", "fucntion=function", "funtion=function",
        "retreive=retrieve", "retrive=retrieve", "udpate=update", "upate=update", "instal=install",
        "isntall=install", "instaled=installed", "requried=required", "requird=required", "becuase=because",
        "becasue=because", "beacuse=because", "becouse=because", "freindly=friendly", "langauge=language",
        "lenght=length", "lenghts=lengths", "widht=width", "heigth=height", "dependancy=dependency",
        "dependancies=dependencies", "sucess=success", "succes=success", "sucessful=successful",
        "successfull=successful", "faild=failed", "errror=error", "eror=error", "erorr=error", "mesage=message",
        "mesages=messages", "tikcet=ticket", "tiket=ticket", "ticktes=tickets", "custmer=customer",
        "customeer=customer", "cutomer=customer", "acount=account", "accoutn=account", "pasword=password",
        "passord=password", "usename=username", "usernmae=username", "serivce=service", "servce=service",
        "databse=database", "databsae=database", "qurey=query", "querry=query", "queary=query", "colum=column",
        "colummn=column", "indeex=index", "reponse=response", "respone=response", "reqest=request", "requst=request",
        "authenication=authentication", "authentification=authentication", "permision=permission",
        "permisions=permissions", "configuation=configuration", "configuraton=configuration",
        "confguration=configuration", "deploment=deployment", "deployement=deployment", "repositry=repository",
        "repositary=repository", "repoistory=repository", "commti=commit", "comit=commit", "commited=committed",
        "commiting=committing", "branhc=branch", "brach=branch", "mergre=merge", "worflow=workflow",
        // Words that are joined or split wrongly
        "alot=a lot", "everytime=every time", "infront=in front", "incase=in case", "eachother=each other",
        "aswell=as well", "thankyou=thank you", "thesame=the same", "atleast=at least", "alittle=a little",
        "abit=a bit", "sortof=sort of", "kindof=kind of", "assoon=as soon",
        // Contractions missing their apostrophe
        "cant=can't", "dont=don't", "wont=won't", "doesnt=doesn't", "didnt=didn't", "isnt=isn't", "arent=aren't",
        "wasnt=wasn't", "werent=weren't", "wouldnt=wouldn't", "couldnt=couldn't", "shouldnt=shouldn't",
        "havent=haven't", "hasnt=hasn't", "hadnt=hadn't", "youre=you're", "youve=you've", "theyre=they're",
        "theres=there's", "thats=that's", "wheres=where's", "whats=what's", "lets=let's", "im=I'm", "ive=I've",
        // Everyday slips
        "agian=again", "aginst=against", "agaisnt=against", "apparant=apparent", "apropriate=appropriate",
        "availible=available", "avaialble=available", "availble=available", "recieve=receive", "responce=response",
        "extention=extension", "extened=extended", "exented=extended", "independant=independent",
        "ocasion=occasion", "occassion=occasion", "posible=possible", "possable=possible", "suport=support",
        "supprt=support", "suported=supported", "suporting=supporting", "recomendation=recommendation",
        "recomendations=recommendations", "temprature=temperature", "tempature=temperature", "prefered=preferred",
        "occurance=occurrence", "maintainance=maintenance", "maintenence=maintenance", "substract=subtract",
        "aquire=acquire", "aquired=acquired", "nothign=nothing", "nothng=nothing", "somethign=something",
        "somthing=something", "someting=something", "anythign=anything", "anyting=anything", "evertyhing=everything",
        "whcih=which", "wehn=when", "whne=when", "thna=than", "hten=then", "wokring=working", "wroking=working",
        "worrking=working", "genrate=generate", "genrate=generate", "sepcify=specify", "specifc=specific",
        "exmaples=examples", "exmple=example", "exapmle=example", "alwyas=always", "alwasy=always",
        "managment=management", "managemnt=management", "devlopment=development", "developement=development",
        "documnet=document", "documnt=document", "chek=check", "chcek=check", "chekc=check", "adress=address",
        "adres=address", "addres=address", "mkae=make", "shoudl=should", "shoud=should", "woudl=would",
        "coudl=could", "colud=could", "yuo=you", "yoru=your", "pleas=please", "plese=please",
        "morining=morning", "tomorow=tomorrow", "tommorow=tomorrow", "yestarday=yesterday", "yesterdy=yesterday",
        "helo=hello", "hallo=hello");

    private static Dictionary<string, string> Build(params string[] pairs)
    {
        var map = new Dictionary<string, string>(pairs.Length, StringComparer.Ordinal);
        // A repeated key simply wins with the later entry: a typo in this list can never break the app at startup.
        foreach (var pair in pairs)
        {
            var cut = pair.IndexOf('=');
            if (cut <= 0 || cut == pair.Length - 1) continue;
            var wrong = pair[..cut].Trim();
            var right = pair[(cut + 1)..].Trim();
            if (wrong.Length == 0 || right.Length == 0) continue;
            map[wrong] = right;
        }
        return map;
    }
}
