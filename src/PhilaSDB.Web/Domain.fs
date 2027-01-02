module PhilaSDB.Web.Domain

open System

type WebsiteConfig =
    { YouTubeApiKey: string
      YouTubeChannelId: string
      InternalWebhookSecret: string
      DefaultHlsUrl: string
      LivestreamInternalUrl: string
      BibleBaseUrl: string }

type LivestreamStatus =
    { IsLive: bool
      HlsUrl: string option
      UpdatedAt: DateTimeOffset }

type SermonItem =
    { VideoId: string
      Title: string
      PublishedAt: DateTimeOffset
      ThumbnailUrl: string }

type AnnouncementLink = { Href: string; Name: string }

type Announcement =
    { StartDate: string
      EndDate: string option
      Time: string option
      Description: string
      AdditionalInfo: string option
      Location: string option
      Link: AnnouncementLink option }

type SabbathSchoolLesson =
    { Topic: string
      Study: string
      Background: string
      Devotional: string }

type SongInfo =
    { Title: string
      Hymnal: string option
      HymnNumber: string option
      Artist: string option
      AdditionalInfo: string option
      Url: string option }

type SongRef =
    | HymnNumber of int
    | CustomSong of SongInfo

type MessageInfo = { Title: string; Speaker: string }

type CommunionInfo =
    { Name: string
      Description: string
      Songs: SongRef list }

type WorshipItem =
    | WorshipLeader of name: string
    | ThoughtOfTheDay of reference: string * presentedBy: string option
    | SongItem of label: string * song: SongRef * presentedBy: string option
    | TextItem of label: string * content: string option * italic: bool * small: bool * presentedBy: string option
    | ScriptureItem of label: string * reference: string * showPassage: bool * presentedBy: string option
    | TithesAndOffering of song: SongRef * presentedBy: string option
    | Youth
    | MessageItem of message: MessageInfo
    | CommunionItem of communion: CommunionInfo
    | CustomItem of label: string * content: string option * song: SongRef option * presentedBy: string option

type Bulletin =
    { Date: string
      ParsedDate: DateOnly
      SabbathSchool: SabbathSchoolLesson
      Announcements: Announcement list
      Notes: string list
      WorshipService: WorshipItem list }
