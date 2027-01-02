import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'

export type GlossaryLanguage = 'ja' | 'ko' | 'zh'

export interface GlossaryEntry {
  /** The term as shown in the card. Never translated: it is the word being explained. */
  term: string
  script: string | null
  /** The language the word comes from. Null for an English word, which shows no label. */
  lang: GlossaryLanguage | null
  /** Lowercase spellings to match. A leading hyphen marks a name suffix such as `-kun`. */
  aliases: readonly string[]
  /** English spellings of the same word, matched in tags only. */
  tagAliases?: readonly string[]
  definition: MessageDescriptor
  pair?: string
  /** In synopses, only explained on a series carrying one of these tags. Tags always explain. */
  context?: readonly string[]
  /** Sexual content: explained only when the user's content rating allows erotica or above. */
  explicit?: true
  /** Explained on tag chips only, never in synopses (the word is too common in English prose). */
  tagsOnly?: true
  /** The only tags this is explained in, for a word that means something ordinary in others. */
  onlyIn?: readonly string[]
  /** A proper noun, so synopses match it capitalised as well. */
  proper?: true
  /** In synopses, only matched when the next word is one of these. */
  follow?: readonly string[]
}

const ERA = ['period', 'periods', 'era', 'eras', 'dynasty', 'jidai']
const MARTIAL = ['Wuxia', 'Xianxia', 'Murim', 'Cultivation', 'Martial Arts', 'Xuanhuan']

/**
 * Loanwords from Japanese, Korean and Chinese that turn up in tags and synopses, each with a
 * definition that stands on its own: never "short for X" without saying what X means.
 *
 * Curated against the MangaBaka catalogue: every term appears in a tag name or in at least thirty
 * synopses as a plain lowercase word. Not shown at all in the Japanese, Korean or Chinese interface.
 */
export const LOANWORDS: readonly GlossaryEntry[] = [
  {
    term: 'Shounen',
    script: '少年',
    lang: 'ja',
    aliases: ['shounen', 'shonen'],
    definition: msg({
      message: `Manga aimed at boys and teenage boys, often built around action, rivals and growing stronger.`,
      comment: `Glossary: what the manga term "Shounen" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    pair: 'Shoujo',
  },
  {
    term: 'Shoujo',
    script: '少女',
    lang: 'ja',
    aliases: ['shoujo', 'shojo'],
    definition: msg({
      message: `Manga aimed at girls and teenage girls, often centred on relationships and feelings.`,
      comment: `Glossary: what the manga term "Shoujo" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    pair: 'Shounen',
  },
  {
    term: 'Seinen',
    script: '青年',
    lang: 'ja',
    aliases: ['seinen'],
    definition: msg({
      message: `Manga aimed at adult men, often with darker or more complex stories than manga for teenagers.`,
      comment: `Glossary: what the manga term "Seinen" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    pair: 'Josei',
  },
  {
    term: 'Josei',
    script: '女性',
    lang: 'ja',
    aliases: ['josei'],
    definition: msg({
      message: `Manga aimed at adult women, often about work, relationships and everyday adult life.`,
      comment: `Glossary: what the manga term "Josei" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    pair: 'Seinen',
  },
  {
    term: 'Kodomo',
    script: '子供',
    lang: 'ja',
    aliases: ['kodomo'],
    definition: msg({
      message: `Manga aimed at young children.`,
      comment: `Glossary: what the manga term "Kodomo" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Manhwa',
    script: '만화',
    lang: 'ko',
    aliases: ['manhwa', 'manwha'],
    definition: msg({
      message: `Comics from Korea.`,
      comment: `Glossary: what the manga term "Manhwa" (Korean) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Manhua',
    script: '漫画',
    lang: 'zh',
    aliases: ['manhua'],
    definition: msg({
      message: `Comics from China, Hong Kong or Taiwan.`,
      comment: `Glossary: what the manga term "Manhua" (Chinese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Webtoon',
    script: '웹툰',
    lang: 'ko',
    aliases: ['webtoon', 'webtoons'],
    definition: msg({
      message: `A comic made to be read by scrolling down a phone screen, usually in full colour. The format started on Korean web platforms.`,
      comment: `Glossary: what the manga term "Webtoon" (Korean) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Doujinshi',
    script: '同人誌',
    lang: 'ja',
    aliases: ['doujinshi', 'doujinshis', 'doujin', 'doujins', 'dojinshi'],
    definition: msg({
      message: `Self-published comics, often fan-made stories using characters from an existing series.`,
      comment: `Glossary: what the manga term "Doujinshi" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Doujinshika',
    script: null,
    lang: 'ja',
    aliases: ['doujinshika'],
    definition: msg({
      message: `A person who makes doujinshi, self-published comics that are often fan-made.`,
      comment: `Glossary: what the manga term "Doujinshika" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Mangaka',
    script: '漫画家',
    lang: 'ja',
    aliases: ['mangaka', 'mangakas', 'manga-ka'],
    definition: msg({
      message: `A manga artist or author.`,
      comment: `Glossary: what the manga term "Mangaka" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Tankoubon',
    script: '単行本',
    lang: 'ja',
    aliases: ['tankoubon', 'tankobon', 'tankobons', 'tankoubons'],
    definition: msg({
      message: `A collected volume of chapters that first ran in a magazine. The standard book format for manga.`,
      comment: `Glossary: what the manga term "Tankoubon" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Omake',
    script: 'おまけ',
    lang: 'ja',
    aliases: ['omake', 'omakes'],
    definition: msg({
      message: `Bonus pages, such as short gags, sketches or notes from the author, usually at the end of a volume.`,
      comment: `Glossary: what the manga term "Omake" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Yonkoma',
    script: '四コマ',
    lang: 'ja',
    aliases: ['yonkoma', '4-koma'],
    definition: msg({
      message: `A comic strip of four panels read top to bottom, usually ending in a gag.`,
      comment: `Glossary: what the manga term "Yonkoma" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Gekiga',
    script: '劇画',
    lang: 'ja',
    aliases: ['gekiga'],
    definition: msg({
      message: `A realistic, serious style of manga for adults that grew in the 1950s and 1960s.`,
      comment: `Glossary: what the manga term "Gekiga" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Chibi',
    script: 'ちび',
    lang: 'ja',
    aliases: ['chibi'],
    definition: msg({
      message: `A drawing style with big heads and small bodies, used for cute or comic moments.`,
      comment: `Glossary: what the manga term "Chibi" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Seiyuu',
    script: '声優',
    lang: 'ja',
    aliases: ['seiyuu', 'seiyu'],
    definition: msg({
      message: `A voice actor for anime, games or drama CDs.`,
      comment: `Glossary: what the manga term "Seiyuu" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Gaijin',
    script: '外人',
    lang: 'ja',
    aliases: ['gaijin'],
    definition: msg({
      message: `A foreigner, someone who is not Japanese. The word can sound rude.`,
      comment: `Glossary: what the manga term "Gaijin" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Seme',
    script: '攻め',
    lang: 'ja',
    aliases: ['seme'],
    definition: msg({
      message: `The more active or leading partner in a male couple.`,
      comment: `Glossary: what the manga term "Seme" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    pair: 'Uke',
  },
  {
    term: 'Uke',
    script: '受け',
    lang: 'ja',
    aliases: ['uke'],
    definition: msg({
      message: `The more passive or receiving partner in a male couple.`,
      comment: `Glossary: what the manga term "Uke" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    pair: 'Seme',
  },
  {
    term: 'BL',
    script: 'ボーイズラブ',
    lang: 'ja',
    aliases: ['bl', 'boys-love'],
    definition: msg({
      message: `Boys' Love: stories about romance between men, mostly written for women.`,
      comment: `Glossary: what the manga term "BL" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    pair: 'GL',
  },
  {
    term: 'GL',
    script: 'ガールズラブ',
    lang: 'ja',
    aliases: ['gl', 'girls-love'],
    definition: msg({
      message: `Girls' Love: stories about romance between women.`,
      comment: `Glossary: what the manga term "GL" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    pair: 'BL',
  },
  {
    term: 'Yaoi',
    script: 'やおい',
    lang: 'ja',
    aliases: ['yaoi'],
    definition: msg({
      message: `Romance between men, usually with sexual content.`,
      comment: `Glossary: what the manga term "Yaoi" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    pair: 'Yuri',
  },
  {
    term: 'Yuri',
    script: '百合',
    lang: 'ja',
    aliases: ['yuri'],
    definition: msg({
      message: `Romance or close bonds between women. The word means lily.`,
      comment: `Glossary: what the manga term "Yuri" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    pair: 'Yaoi',
    context: ['Yuri', 'Shoujo Ai', 'Girls Love', 'Baihe', 'GL Isekai'],
  },
  {
    term: 'Shounen ai',
    script: '少年愛',
    lang: 'ja',
    aliases: ['shounen ai', 'shonen ai', 'shounen-ai', 'shonen-ai'],
    definition: msg({
      message: `Romance between boys or men without explicit sexual content.`,
      comment: `Glossary: what the manga term "Shounen ai" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    pair: 'Shoujo ai',
  },
  {
    term: 'Shoujo ai',
    script: '少女愛',
    lang: 'ja',
    aliases: ['shoujo ai', 'shojo ai', 'shoujo-ai', 'shojo-ai'],
    definition: msg({
      message: `Romance between girls or women without explicit sexual content.`,
      comment: `Glossary: what the manga term "Shoujo ai" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    pair: 'Shounen ai',
  },
  {
    term: 'Yuri danshi',
    script: '百合男子',
    lang: 'ja',
    aliases: ['yuri danshi'],
    definition: msg({
      message: `A man who is a fan of stories about romance between women.`,
      comment: `Glossary: what the manga term "Yuri danshi" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Danmei',
    script: '耽美',
    lang: 'zh',
    aliases: ['danmei'],
    definition: msg({
      message: `Chinese stories about romance between men, mostly web novels and their adaptations.`,
      comment: `Glossary: what the manga term "Danmei" (Chinese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Baihe',
    script: '百合',
    lang: 'zh',
    aliases: ['baihe'],
    definition: msg({
      message: `Chinese stories about romance between women. The word means lily.`,
      comment: `Glossary: what the manga term "Baihe" (Chinese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Bara',
    script: '薔薇',
    lang: 'ja',
    aliases: ['bara'],
    definition: msg({
      message: `Gay manga about muscular, masculine men, usually made by and for gay men. The word means rose.`,
      comment: `Glossary: what the manga term "Bara" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    context: ['Bara', 'Yaoi', 'Shounen Ai'],
  },
  {
    term: 'Fujoshi',
    script: '腐女子',
    lang: 'ja',
    aliases: ['fujoshi'],
    definition: msg({
      message: `A woman who is a fan of stories about romance between men.`,
      comment: `Glossary: what the manga term "Fujoshi" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    pair: 'Fudanshi',
  },
  {
    term: 'Fudanshi',
    script: '腐男子',
    lang: 'ja',
    aliases: ['fudanshi'],
    definition: msg({
      message: `A man who is a fan of stories about romance between men.`,
      comment: `Glossary: what the manga term "Fudanshi" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    pair: 'Fujoshi',
  },
  {
    term: 'Ecchi',
    script: 'エッチ',
    lang: 'ja',
    aliases: ['ecchi'],
    definition: msg({
      message: `Sexual humour and fan service without explicit sex.`,
      comment: `Glossary: what the manga term "Ecchi" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Hentai',
    script: '変態',
    lang: 'ja',
    aliases: ['hentai'],
    definition: msg({
      message: `Outside Japan, sexually explicit manga or anime. In Japanese the word means pervert.`,
      comment: `Glossary: what the manga term "Hentai" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    explicit: true,
  },
  {
    term: 'Eroge',
    script: 'エロゲー',
    lang: 'ja',
    aliases: ['eroge'],
    definition: msg({
      message: `An erotic video game, usually a visual novel.`,
      comment: `Glossary: what the manga term "Eroge" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    explicit: true,
  },
  {
    term: 'Ero guro',
    script: 'エログロ',
    lang: 'ja',
    aliases: ['ero guro', 'ero-guro', 'eroguro'],
    definition: msg({
      message: `Works that mix the erotic with the grotesque.`,
      comment: `Glossary: what the manga term "Ero guro" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    explicit: true,
  },
  {
    term: 'Guro',
    script: 'グロ',
    lang: 'ja',
    aliases: ['guro'],
    definition: msg({
      message: `Graphic gore and body horror.`,
      comment: `Glossary: what the manga term "Guro" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    explicit: true,
  },
  {
    term: 'Netorare',
    script: '寝取られ',
    lang: 'ja',
    aliases: ['netorare'],
    definition: msg({
      message: `A story where a character's partner is taken by someone else, told from the side of the one who loses them.`,
      comment: `Glossary: what the manga term "Netorare" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    pair: 'Netori',
    explicit: true,
  },
  {
    term: 'Netori',
    script: '寝取り',
    lang: 'ja',
    aliases: ['netori'],
    definition: msg({
      message: `A story where a character takes someone else's partner, told from the taker's side.`,
      comment: `Glossary: what the manga term "Netori" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    pair: 'Netorare',
    explicit: true,
  },
  {
    term: 'NTR',
    script: '寝取られ',
    lang: 'ja',
    aliases: ['ntr'],
    definition: msg({
      message: `Short for netorare: a story where a character's partner is taken by someone else, told from the side of the one who loses them.`,
      comment: `Glossary: what the manga term "NTR" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    explicit: true,
  },
  {
    term: 'Lolicon',
    script: 'ロリコン',
    lang: 'ja',
    aliases: ['lolicon'],
    definition: msg({
      message: `Sexual interest in young-looking girl characters, or works built around it.`,
      comment: `Glossary: what the manga term "Lolicon" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    pair: 'Shotacon',
    explicit: true,
  },
  {
    term: 'Loli',
    script: 'ロリ',
    lang: 'ja',
    aliases: ['loli', 'lolis'],
    tagAliases: ['lolita'],
    definition: msg({
      message: `A girl character who looks very young.`,
      comment: `Glossary: what the manga term "Loli" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    pair: 'Shota',
    explicit: true,
  },
  {
    term: 'Shotacon',
    script: 'ショタコン',
    lang: 'ja',
    aliases: ['shotacon'],
    definition: msg({
      message: `Sexual interest in young-looking boy characters, or works built around it.`,
      comment: `Glossary: what the manga term "Shotacon" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    pair: 'Lolicon',
    explicit: true,
  },
  {
    term: 'Shota',
    script: 'ショタ',
    lang: 'ja',
    aliases: ['shota', 'shotas'],
    definition: msg({
      message: `A boy character who looks very young.`,
      comment: `Glossary: what the manga term "Shota" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    pair: 'Loli',
    explicit: true,
  },
  {
    term: 'Futanari',
    script: 'ふたなり',
    lang: 'ja',
    aliases: ['futanari', 'futa'],
    definition: msg({
      message: `A character with both male and female genitals.`,
      comment: `Glossary: what the manga term "Futanari" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    explicit: true,
  },
  {
    term: 'Ahegao',
    script: 'アヘ顔',
    lang: 'ja',
    aliases: ['ahegao'],
    definition: msg({
      message: `An exaggerated face of sexual pleasure, with eyes rolled up and tongue out.`,
      comment: `Glossary: what the manga term "Ahegao" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    explicit: true,
  },
  {
    term: 'Oyakodon',
    script: '親子丼',
    lang: 'ja',
    aliases: ['oyakodon'],
    definition: msg({
      message: `Sex with a parent and their child. Named after a chicken and egg rice bowl.`,
      comment: `Glossary: what the manga term "Oyakodon" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    explicit: true,
  },
  {
    term: 'Nakadashi',
    script: '中出し',
    lang: 'ja',
    aliases: ['nakadashi'],
    definition: msg({
      message: `Ejaculation inside a partner.`,
      comment: `Glossary: what the manga term "Nakadashi" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    explicit: true,
  },
  {
    term: 'Paizuri',
    script: 'パイズリ',
    lang: 'ja',
    aliases: ['paizuri'],
    tagAliases: ['boobjob'],
    definition: msg({
      message: `A sex act using the breasts.`,
      comment: `Glossary: what the manga term "Paizuri" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    explicit: true,
  },
  {
    term: 'Bukkake',
    script: 'ぶっかけ',
    lang: 'ja',
    aliases: ['bukkake'],
    definition: msg({
      message: `Ejaculation onto a partner, usually by several people.`,
      comment: `Glossary: what the manga term "Bukkake" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    explicit: true,
  },
  {
    term: 'Chikan',
    script: '痴漢',
    lang: 'ja',
    aliases: ['chikan'],
    definition: msg({
      message: `Groping a stranger, usually on a crowded train.`,
      comment: `Glossary: what the manga term "Chikan" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    explicit: true,
  },
  {
    term: 'Omorashi',
    script: 'お漏らし',
    lang: 'ja',
    aliases: ['omorashi'],
    definition: msg({
      message: `Wetting oneself, as a fetish.`,
      comment: `Glossary: what the manga term "Omorashi" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    explicit: true,
  },
  {
    term: 'Ryona',
    script: 'リョナ',
    lang: 'ja',
    aliases: ['ryona'],
    definition: msg({
      message: `Works where characters, usually women, are hurt or beaten, for readers who find that appealing.`,
      comment: `Glossary: what the manga term "Ryona" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    explicit: true,
  },
  {
    term: 'Nyotaimori',
    script: '女体盛り',
    lang: 'ja',
    aliases: ['nyotaimori'],
    definition: msg({
      message: `Serving food on a naked body.`,
      comment: `Glossary: what the manga term "Nyotaimori" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    explicit: true,
  },
  {
    term: 'Tsundere',
    script: 'ツンデレ',
    lang: 'ja',
    aliases: ['tsundere', 'tsunderes'],
    definition: msg({
      message: `A character who acts cold or prickly toward someone they like, and only slowly shows their soft side.`,
      comment: `Glossary: what the manga term "Tsundere" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Yandere',
    script: 'ヤンデレ',
    lang: 'ja',
    aliases: ['yandere', 'yanderes'],
    definition: msg({
      message: `A character whose love turns obsessive and sometimes violent.`,
      comment: `Glossary: what the manga term "Yandere" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Kuudere',
    script: 'クーデレ',
    lang: 'ja',
    aliases: ['kuudere'],
    definition: msg({
      message: `A calm, cool character who rarely shows feelings but cares deeply.`,
      comment: `Glossary: what the manga term "Kuudere" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Dandere',
    script: 'ダンデレ',
    lang: 'ja',
    aliases: ['dandere'],
    definition: msg({
      message: `A quiet, shy character who opens up around people they trust.`,
      comment: `Glossary: what the manga term "Dandere" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Deredere',
    script: 'デレデレ',
    lang: 'ja',
    aliases: ['deredere'],
    definition: msg({
      message: `A character who is openly sweet and affectionate.`,
      comment: `Glossary: what the manga term "Deredere" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Himedere',
    script: '姫デレ',
    lang: 'ja',
    aliases: ['himedere', 'oujidere'],
    definition: msg({
      message: `A character who wants to be treated like a princess (himedere) or prince (oujidere).`,
      comment: `Glossary: what the manga term "Himedere" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Gou-dere',
    script: '豪デレ',
    lang: 'ja',
    aliases: ['gou-dere', 'goudere'],
    definition: msg({
      message: `A character whose love shows as pushy, over-the-top devotion.`,
      comment: `Glossary: what the manga term "Gou-dere" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Mayadere',
    script: 'マヤデレ',
    lang: 'ja',
    aliases: ['mayadere'],
    definition: msg({
      message: `An enemy or villain who falls for the protagonist and changes sides.`,
      comment: `Glossary: what the manga term "Mayadere" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Moe',
    script: '萌え',
    lang: 'ja',
    aliases: ['moe'],
    definition: msg({
      message: `A strong fond feeling toward a cute character, or the cute style meant to cause it.`,
      comment: `Glossary: what the manga term "Moe" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Gap moe',
    script: 'ギャップ萌え',
    lang: 'ja',
    aliases: ['gap moe', 'gap-moe'],
    definition: msg({
      message: `The appeal of a character showing a side that clashes with their usual image, like a tough person who loves kittens.`,
      comment: `Glossary: what the manga term "Gap moe" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Bishounen',
    script: '美少年',
    lang: 'ja',
    aliases: ['bishounen', 'bishonen'],
    definition: msg({
      message: `A beautiful young man with delicate features.`,
      comment: `Glossary: what the manga term "Bishounen" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    pair: 'Bishoujo',
  },
  {
    term: 'Bishoujo',
    script: '美少女',
    lang: 'ja',
    aliases: ['bishoujo', 'bishojo'],
    definition: msg({
      message: `A beautiful young girl.`,
      comment: `Glossary: what the manga term "Bishoujo" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    pair: 'Bishounen',
  },
  {
    term: 'Ikemen',
    script: 'イケメン',
    lang: 'ja',
    aliases: ['ikemen'],
    definition: msg({
      message: `A good-looking, stylish man.`,
      comment: `Glossary: what the manga term "Ikemen" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Genki',
    script: '元気',
    lang: 'ja',
    aliases: ['genki'],
    definition: msg({
      message: `Cheerful and full of energy.`,
      comment: `Glossary: what the manga term "Genki" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Yamato nadeshiko',
    script: '大和撫子',
    lang: 'ja',
    aliases: ['yamato nadeshiko', 'nadeshiko'],
    definition: msg({
      message: `The traditional ideal of a graceful, modest and devoted Japanese woman.`,
      comment: `Glossary: what the manga term "Yamato nadeshiko" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Ojou-sama',
    script: 'お嬢様',
    lang: 'ja',
    aliases: ['ojou-sama', 'ojousama', 'ojou', 'ojou-san', 'ojousan'],
    definition: msg({
      message: `A young lady from a rich or noble family, often refined and sometimes haughty. Also how servants address her.`,
      comment: `Glossary: what the manga term "Ojou-sama" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Ore-sama',
    script: '俺様',
    lang: 'ja',
    aliases: ['ore-sama', 'oresama'],
    definition: msg({
      message: `An arrogant, domineering man. From a self-important way of saying "I".`,
      comment: `Glossary: what the manga term "Ore-sama" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Wanko',
    script: 'ワンコ',
    lang: 'ja',
    aliases: ['wanko'],
    definition: msg({
      message: `A puppy-like character: loyal, eager and openly devoted.`,
      comment: `Glossary: what the manga term "Wanko" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Kemonomimi',
    script: '獣耳',
    lang: 'ja',
    aliases: ['kemonomimi'],
    definition: msg({
      message: `A human character with animal ears, and often a tail.`,
      comment: `Glossary: what the manga term "Kemonomimi" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Nekomimi',
    script: '猫耳',
    lang: 'ja',
    aliases: ['nekomimi'],
    definition: msg({
      message: `A human character with cat ears.`,
      comment: `Glossary: what the manga term "Nekomimi" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Kemono',
    script: '獣',
    lang: 'ja',
    aliases: ['kemono'],
    definition: msg({
      message: `An animal character with human traits, such as walking upright and talking.`,
      comment: `Glossary: what the manga term "Kemono" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Otaku',
    script: 'オタク',
    lang: 'ja',
    aliases: ['otaku'],
    definition: msg({
      message: `A devoted fan of a hobby, usually anime, manga or games.`,
      comment: `Glossary: what the manga term "Otaku" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Hikikomori',
    script: '引きこもり',
    lang: 'ja',
    aliases: ['hikikomori'],
    definition: msg({
      message: `Someone who withdraws from society and stays shut in at home for months or years.`,
      comment: `Glossary: what the manga term "Hikikomori" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Chuunibyou',
    script: '中二病',
    lang: 'ja',
    aliases: ['chuunibyou', 'chuunibyo', 'chunibyo', 'chuuni'],
    definition: msg({
      message: `A teenager who acts as if they have secret powers or a dark destiny. Literally "eighth-grader syndrome".`,
      comment: `Glossary: what the manga term "Chuunibyou" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Gyaru',
    script: 'ギャル',
    lang: 'ja',
    aliases: ['gyaru'],
    definition: msg({
      message: `A young woman in a flashy fashion style, with bold makeup, dyed hair and often a tan.`,
      comment: `Glossary: what the manga term "Gyaru" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    pair: 'Gyaruo',
  },
  {
    term: 'Gyaruo',
    script: 'ギャル男',
    lang: 'ja',
    aliases: ['gyaruo'],
    definition: msg({
      message: `A young man in a flashy fashion style, with styled dyed hair, a tan and showy clothes.`,
      comment: `Glossary: what the manga term "Gyaruo" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    pair: 'Gyaru',
  },
  {
    term: 'Kuro gyaru',
    script: '黒ギャル',
    lang: 'ja',
    aliases: ['kuro gyaru', 'kurogyaru'],
    definition: msg({
      message: `A young woman in the flashy gyaru fashion style, with deeply tanned skin.`,
      comment: `Glossary: what the manga term "Kuro gyaru" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    pair: 'Shiro gyaru',
  },
  {
    term: 'Shiro gyaru',
    script: '白ギャル',
    lang: 'ja',
    aliases: ['shiro gyaru', 'shirogyaru'],
    definition: msg({
      message: `A young woman in the flashy gyaru fashion style, with pale skin.`,
      comment: `Glossary: what the manga term "Shiro gyaru" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    pair: 'Kuro gyaru',
  },
  {
    term: 'Kogal',
    script: 'コギャル',
    lang: 'ja',
    aliases: ['kogal', 'kogals'],
    definition: msg({
      message: `A 1990s high school girl in a flashy fashion style, with dyed hair, a tan and loose socks.`,
      comment: `Glossary: what the manga term "Kogal" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Yankee',
    script: 'ヤンキー',
    lang: 'ja',
    aliases: ['yankee', 'yankees', 'yanki'],
    definition: msg({
      message: `A Japanese delinquent, often with bleached hair and a fighting reputation.`,
      comment: `Glossary: what the manga term "Yankee" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    context: ['Delinquents', 'Sukeban', 'Bosozoku'],
  },
  {
    term: 'Sukeban',
    script: 'スケバン',
    lang: 'ja',
    aliases: ['sukeban'],
    definition: msg({
      message: `A girl delinquent, often the leader of a girl gang.`,
      comment: `Glossary: what the manga term "Sukeban" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Salaryman',
    script: 'サラリーマン',
    lang: 'ja',
    aliases: ['salaryman', 'salarymen'],
    definition: msg({
      message: `A salaried office worker, usually a man with long hours at one company.`,
      comment: `Glossary: what the manga term "Salaryman" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Tsukkomi',
    script: 'ツッコミ',
    lang: 'ja',
    aliases: ['tsukkomi'],
    definition: msg({
      message: `The straight man in a comedy pair, who reacts to the funny one with retorts.`,
      comment: `Glossary: what the manga term "Tsukkomi" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Senpai',
    script: '先輩',
    lang: 'ja',
    aliases: ['senpai', 'sempai', 'senpais'],
    definition: msg({
      message: `Someone senior to you at school or work.`,
      comment: `Glossary: what the manga term "Senpai" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    pair: 'Kouhai',
  },
  {
    term: 'Kouhai',
    script: '後輩',
    lang: 'ja',
    aliases: ['kouhai', 'kohai'],
    definition: msg({
      message: `Someone junior to you at school or work.`,
      comment: `Glossary: what the manga term "Kouhai" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    pair: 'Senpai',
  },
  {
    term: 'Sensei',
    script: '先生',
    lang: 'ja',
    aliases: ['sensei'],
    definition: msg({
      message: `A teacher. Also a title of respect for doctors, authors, artists and other masters.`,
      comment: `Glossary: what the manga term "Sensei" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Onii-chan',
    script: 'お兄ちゃん',
    lang: 'ja',
    aliases: ['onii-chan', 'oniichan', 'onii-san', 'oniisan', 'onii-sama', 'oniisama', 'nii-san', 'niisan', 'nii-chan', 'niichan', 'onii'],
    definition: msg({
      message: `Big brother. Also used for a young man the speaker looks up to. The ending sets the tone: -chan fond, -san polite, -sama formal.`,
      comment: `Glossary: what the manga term "Onii-chan" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    pair: 'Onee-chan',
  },
  {
    term: 'Onee-chan',
    script: 'お姉ちゃん',
    lang: 'ja',
    aliases: ['onee-chan', 'oneechan', 'onee-san', 'oneesan', 'onee-sama', 'oneesama', 'nee-san', 'neesan', 'nee-chan', 'neechan', 'onee'],
    definition: msg({
      message: `Big sister. Also used for a young woman the speaker looks up to. The ending sets the tone: -chan fond, -san polite, -sama formal.`,
      comment: `Glossary: what the manga term "Onee-chan" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    pair: 'Onii-chan',
  },
  {
    term: 'Imouto',
    script: '妹',
    lang: 'ja',
    aliases: ['imouto', 'imoutos'],
    definition: msg({
      message: `Little sister.`,
      comment: `Glossary: what the manga term "Imouto" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: '-san',
    script: 'さん',
    lang: 'ja',
    aliases: ['-san'],
    definition: msg({
      message: `A polite ending added to a name, like Mr. or Ms.`,
      comment: `Glossary: what the manga term "-san" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: '-kun',
    script: '君',
    lang: 'ja',
    aliases: ['-kun'],
    definition: msg({
      message: `A familiar ending added to a name, mostly for boys and younger men.`,
      comment: `Glossary: what the manga term "-kun" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: '-chan',
    script: 'ちゃん',
    lang: 'ja',
    aliases: ['-chan'],
    definition: msg({
      message: `An affectionate ending added to a name, for children, close friends and cute things.`,
      comment: `Glossary: what the manga term "-chan" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: '-sama',
    script: '様',
    lang: 'ja',
    aliases: ['-sama'],
    definition: msg({
      message: `A very respectful ending added to a name, for people of high rank.`,
      comment: `Glossary: what the manga term "-sama" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Hyung',
    script: '형',
    lang: 'ko',
    aliases: ['hyung', 'hyeong', 'hyungnim'],
    definition: msg({
      message: `What a man calls an older man he is close to, including his older brother.`,
      comment: `Glossary: what the manga term "Hyung" (Korean) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Noona',
    script: '누나',
    lang: 'ko',
    aliases: ['noona', 'nuna'],
    definition: msg({
      message: `What a man calls an older woman he is close to, including his older sister.`,
      comment: `Glossary: what the manga term "Noona" (Korean) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Oppa',
    script: '오빠',
    lang: 'ko',
    aliases: ['oppa'],
    definition: msg({
      message: `What a woman calls an older man she is close to, including her older brother or boyfriend.`,
      comment: `Glossary: what the manga term "Oppa" (Korean) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Sunbae',
    script: '선배',
    lang: 'ko',
    aliases: ['sunbae', 'sunbaenim', 'seonbae'],
    definition: msg({
      message: `Someone senior to you at school or work.`,
      comment: `Glossary: what the manga term "Sunbae" (Korean) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    pair: 'Hoobae',
  },
  {
    term: 'Hoobae',
    script: '후배',
    lang: 'ko',
    aliases: ['hoobae', 'hubae'],
    definition: msg({
      message: `Someone junior to you at school or work.`,
      comment: `Glossary: what the manga term "Hoobae" (Korean) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    pair: 'Sunbae',
  },
  {
    term: 'Isekai',
    script: '異世界',
    lang: 'ja',
    aliases: ['isekai', 'isekai\'d', 'isekai-ed', 'isekaid'],
    definition: msg({
      message: `A story where someone is transported to, or reborn in, another world. Literally "other world".`,
      comment: `Glossary: what the manga term "Isekai" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Iyashikei',
    script: '癒し系',
    lang: 'ja',
    aliases: ['iyashikei'],
    definition: msg({
      message: `Gentle, calming stories with little conflict, meant to soothe the reader.`,
      comment: `Glossary: what the manga term "Iyashikei" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Mahou shoujo',
    script: '魔法少女',
    lang: 'ja',
    aliases: ['mahou shoujo', 'mahou shojo', 'mahou-shoujo', 'mahou-shojo'],
    definition: msg({
      message: `Magical girl: a girl who transforms into a costumed heroine with magic powers.`,
      comment: `Glossary: what the manga term "Mahou shoujo" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Henshin',
    script: '変身',
    lang: 'ja',
    aliases: ['henshin'],
    definition: msg({
      message: `A hero's transformation into a powered or costumed form.`,
      comment: `Glossary: what the manga term "Henshin" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Mecha',
    script: 'メカ',
    lang: 'ja',
    aliases: ['mecha', 'mechas'],
    definition: msg({
      message: `Giant robots, usually piloted from inside.`,
      comment: `Glossary: what the manga term "Mecha" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Tokusatsu',
    script: '特撮',
    lang: 'ja',
    aliases: ['tokusatsu'],
    definition: msg({
      message: `Japanese live-action shows full of special effects, such as costumed heroes and giant monsters.`,
      comment: `Glossary: what the manga term "Tokusatsu" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Sentai',
    script: '戦隊',
    lang: 'ja',
    aliases: ['sentai'],
    definition: msg({
      message: `A team of colour-coded costumed heroes, as in the Super Sentai shows.`,
      comment: `Glossary: what the manga term "Sentai" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Kaiju',
    script: '怪獣',
    lang: 'ja',
    aliases: ['kaiju', 'kaijuu', 'kaijus'],
    definition: msg({
      message: `A giant monster, like Godzilla.`,
      comment: `Glossary: what the manga term "Kaiju" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Denpa',
    script: '電波',
    lang: 'ja',
    aliases: ['denpa'],
    definition: msg({
      message: `Strange, unsettling stories about characters who seem out of touch with reality. Literally "radio waves".`,
      comment: `Glossary: what the manga term "Denpa" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Sekai-kei',
    script: 'セカイ系',
    lang: 'ja',
    aliases: ['sekai-kei', 'sekaikei'],
    definition: msg({
      message: `Stories where a small personal relationship decides the fate of the whole world.`,
      comment: `Glossary: what the manga term "Sekai-kei" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Gacha',
    script: 'ガチャ',
    lang: 'ja',
    aliases: ['gacha'],
    definition: msg({
      message: `A random-draw system in games where players spend to win rare characters or items.`,
      comment: `Glossary: what the manga term "Gacha" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Otome game',
    script: '乙女ゲーム',
    lang: 'ja',
    aliases: ['otome', 'otome game', 'otome-game'],
    definition: msg({
      message: `A dating game for women, where the player romances male characters. Otome means maiden.`,
      comment: `Glossary: what the manga term "Otome game" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Murim',
    script: '무림',
    lang: 'ko',
    aliases: ['murim'],
    definition: msg({
      message: `The world of martial artists, sects and clans in Korean stories.`,
      comment: `Glossary: what the manga term "Murim" (Korean) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Chaebol',
    script: '재벌',
    lang: 'ko',
    aliases: ['chaebol', 'chaebols'],
    definition: msg({
      message: `A huge family-run Korean business group, or a member of the rich family that owns one.`,
      comment: `Glossary: what the manga term "Chaebol" (Korean) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Wuxia',
    script: '武侠',
    lang: 'zh',
    aliases: ['wuxia'],
    definition: msg({
      message: `Chinese martial arts adventures about wandering heroes with their own code of honour.`,
      comment: `Glossary: what the manga term "Wuxia" (Chinese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Xianxia',
    script: '仙侠',
    lang: 'zh',
    aliases: ['xianxia'],
    definition: msg({
      message: `Chinese fantasy about people who train body and spirit to become immortal.`,
      comment: `Glossary: what the manga term "Xianxia" (Chinese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Xuanhuan',
    script: '玄幻',
    lang: 'zh',
    aliases: ['xuanhuan'],
    definition: msg({
      message: `Chinese fantasy set in invented worlds that mix magic, martial arts and myth.`,
      comment: `Glossary: what the manga term "Xuanhuan" (Chinese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Qihuan',
    script: '奇幻',
    lang: 'zh',
    aliases: ['qihuan'],
    definition: msg({
      message: `Chinese fantasy in a Western-style setting.`,
      comment: `Glossary: what the manga term "Qihuan" (Chinese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Xiuxian',
    script: '修仙',
    lang: 'zh',
    aliases: ['xiuxian'],
    definition: msg({
      message: `Training body and spirit to become an immortal.`,
      comment: `Glossary: what the manga term "Xiuxian" (Chinese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Qi',
    script: '气',
    lang: 'zh',
    aliases: ['qi'],
    definition: msg({
      message: `Life energy that fighters build up and control to grow stronger.`,
      comment: `Glossary: what the manga term "Qi" (Chinese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    context: MARTIAL,
  },
  {
    term: 'Dantian',
    script: '丹田',
    lang: 'zh',
    aliases: ['dantian', 'dantians'],
    definition: msg({
      message: `The energy centre below the navel where martial artists store their life energy.`,
      comment: `Glossary: what the manga term "Dantian" (Chinese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Youkai',
    script: '妖怪',
    lang: 'ja',
    aliases: ['youkai', 'yokai', 'youkais', 'yokais'],
    definition: msg({
      message: `Supernatural creatures and spirits from Japanese folklore.`,
      comment: `Glossary: what the manga term "Youkai" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Ayakashi',
    script: '妖',
    lang: 'ja',
    aliases: ['ayakashi'],
    definition: msg({
      message: `A supernatural being or spirit from Japanese folklore.`,
      comment: `Glossary: what the manga term "Ayakashi" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Mononoke',
    script: '物の怪',
    lang: 'ja',
    aliases: ['mononoke'],
    definition: msg({
      message: `A vengeful or possessing spirit.`,
      comment: `Glossary: what the manga term "Mononoke" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Oni',
    script: '鬼',
    lang: 'ja',
    aliases: ['oni', 'onis'],
    definition: msg({
      message: `A horned demon or ogre from Japanese folklore.`,
      comment: `Glossary: what the manga term "Oni" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Kitsune',
    script: '狐',
    lang: 'ja',
    aliases: ['kitsune', 'kitsunes'],
    definition: msg({
      message: `A fox spirit that can take human form, often a trickster.`,
      comment: `Glossary: what the manga term "Kitsune" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Tanuki',
    script: '狸',
    lang: 'ja',
    aliases: ['tanuki'],
    definition: msg({
      message: `A raccoon dog, known in folklore as a shapeshifting prankster.`,
      comment: `Glossary: what the manga term "Tanuki" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Kappa',
    script: '河童',
    lang: 'ja',
    aliases: ['kappa', 'kappas'],
    definition: msg({
      message: `A water creature with a shell and a water-filled dish on its head.`,
      comment: `Glossary: what the manga term "Kappa" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Tengu',
    script: '天狗',
    lang: 'ja',
    aliases: ['tengu'],
    definition: msg({
      message: `A mountain spirit with wings and a long nose or beak.`,
      comment: `Glossary: what the manga term "Tengu" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Bakeneko',
    script: '化け猫',
    lang: 'ja',
    aliases: ['bakeneko'],
    definition: msg({
      message: `A cat with supernatural powers, able to change shape.`,
      comment: `Glossary: what the manga term "Bakeneko" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Nekomata',
    script: '猫又',
    lang: 'ja',
    aliases: ['nekomata'],
    definition: msg({
      message: `A cat spirit with two tails.`,
      comment: `Glossary: what the manga term "Nekomata" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Inugami',
    script: '犬神',
    lang: 'ja',
    aliases: ['inugami'],
    definition: msg({
      message: `A dog spirit bound to a family, used to protect or to curse.`,
      comment: `Glossary: what the manga term "Inugami" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Yuki-onna',
    script: '雪女',
    lang: 'ja',
    aliases: ['yuki-onna', 'yukionna', 'yuki onna'],
    definition: msg({
      message: `A snow woman, a pale spirit who appears in winter storms.`,
      comment: `Glossary: what the manga term "Yuki-onna" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Zashiki-warashi',
    script: '座敷童子',
    lang: 'ja',
    aliases: ['zashiki-warashi', 'zashiki warashi', 'zashikiwarashi'],
    definition: msg({
      message: `A child spirit that lives in a house and brings the family luck.`,
      comment: `Glossary: what the manga term "Zashiki-warashi" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Rokurokubi',
    script: 'ろくろ首',
    lang: 'ja',
    aliases: ['rokurokubi'],
    definition: msg({
      message: `A spirit that looks human but can stretch its neck to great lengths.`,
      comment: `Glossary: what the manga term "Rokurokubi" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Tsukumogami',
    script: '付喪神',
    lang: 'ja',
    aliases: ['tsukumogami'],
    definition: msg({
      message: `An old household object that has come to life as a spirit.`,
      comment: `Glossary: what the manga term "Tsukumogami" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Shikigami',
    script: '式神',
    lang: 'ja',
    aliases: ['shikigami'],
    definition: msg({
      message: `A spirit summoned to serve a sorcerer.`,
      comment: `Glossary: what the manga term "Shikigami" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Onmyouji',
    script: '陰陽師',
    lang: 'ja',
    aliases: ['onmyouji', 'onmyoji'],
    definition: msg({
      message: `A diviner and exorcist of old Japan who used yin-yang magic.`,
      comment: `Glossary: what the manga term "Onmyouji" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Shinigami',
    script: '死神',
    lang: 'ja',
    aliases: ['shinigami'],
    definition: msg({
      message: `A death god who guides or claims souls.`,
      comment: `Glossary: what the manga term "Shinigami" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Kami',
    script: '神',
    lang: 'ja',
    aliases: ['kami', 'kami-sama', 'kamisama'],
    definition: msg({
      message: `A god or spirit in Shinto, Japan's native religion.`,
      comment: `Glossary: what the manga term "Kami" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Miko',
    script: '巫女',
    lang: 'ja',
    aliases: ['miko'],
    definition: msg({
      message: `A shrine maiden who serves at a Shinto shrine.`,
      comment: `Glossary: what the manga term "Miko" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Kotodama',
    script: '言霊',
    lang: 'ja',
    aliases: ['kotodama'],
    definition: msg({
      message: `The belief that words have spiritual power to change the world.`,
      comment: `Glossary: what the manga term "Kotodama" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Gumiho',
    script: '구미호',
    lang: 'ko',
    aliases: ['gumiho', 'kumiho'],
    definition: msg({
      message: `A nine-tailed fox from Korean folklore that can take human form.`,
      comment: `Glossary: what the manga term "Gumiho" (Korean) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Dokkaebi',
    script: '도깨비',
    lang: 'ko',
    aliases: ['dokkaebi'],
    definition: msg({
      message: `A goblin from Korean folklore, often a mischievous trickster.`,
      comment: `Glossary: what the manga term "Dokkaebi" (Korean) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Mudang',
    script: '무당',
    lang: 'ko',
    aliases: ['mudang'],
    definition: msg({
      message: `A Korean shaman who contacts spirits through ritual.`,
      comment: `Glossary: what the manga term "Mudang" (Korean) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Jiangshi',
    script: '僵尸',
    lang: 'zh',
    aliases: ['jiangshi'],
    definition: msg({
      message: `A hopping corpse from Chinese folklore that drains the life of the living.`,
      comment: `Glossary: what the manga term "Jiangshi" (Chinese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Shogun',
    script: '将軍',
    lang: 'ja',
    aliases: ['shogun', 'shoguns', 'shogunate'],
    definition: msg({
      message: `The military ruler of Japan in feudal times. The shogunate is his government.`,
      comment: `Glossary: what the manga term "Shogun" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Daimyo',
    script: '大名',
    lang: 'ja',
    aliases: ['daimyo', 'daimyou', 'daimyos'],
    definition: msg({
      message: `A feudal lord who ruled a domain in old Japan.`,
      comment: `Glossary: what the manga term "Daimyo" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Ronin',
    script: '浪人',
    lang: 'ja',
    aliases: ['ronin', 'ronins'],
    definition: msg({
      message: `A samurai with no master.`,
      comment: `Glossary: what the manga term "Ronin" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Shinobi',
    script: '忍び',
    lang: 'ja',
    aliases: ['shinobi'],
    definition: msg({
      message: `Another word for ninja.`,
      comment: `Glossary: what the manga term "Shinobi" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Yakuza',
    script: 'ヤクザ',
    lang: 'ja',
    aliases: ['yakuza'],
    definition: msg({
      message: `Japanese organised crime gangs.`,
      comment: `Glossary: what the manga term "Yakuza" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Bosozoku',
    script: '暴走族',
    lang: 'ja',
    aliases: ['bosozoku', 'bousouzoku'],
    definition: msg({
      message: `A motorcycle gang known for loud bikes and reckless riding.`,
      comment: `Glossary: what the manga term "Bosozoku" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Oiran',
    script: '花魁',
    lang: 'ja',
    aliases: ['oiran'],
    definition: msg({
      message: `A high-ranking courtesan of old Japan.`,
      comment: `Glossary: what the manga term "Oiran" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Gisaeng',
    script: '기생',
    lang: 'ko',
    aliases: ['gisaeng', 'kisaeng'],
    definition: msg({
      message: `A female entertainer of old Korea, trained in music, dance and poetry.`,
      comment: `Glossary: what the manga term "Gisaeng" (Korean) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Kendo',
    script: '剣道',
    lang: 'ja',
    aliases: ['kendo', 'kendou'],
    definition: msg({
      message: `Japanese fencing with bamboo swords and armour.`,
      comment: `Glossary: what the manga term "Kendo" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Gakuran',
    script: '学ラン',
    lang: 'ja',
    aliases: ['gakuran'],
    definition: msg({
      message: `The black, high-collared school uniform worn by Japanese boys.`,
      comment: `Glossary: what the manga term "Gakuran" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Fundoshi',
    script: '褌',
    lang: 'ja',
    aliases: ['fundoshi'],
    definition: msg({
      message: `A traditional Japanese loincloth.`,
      comment: `Glossary: what the manga term "Fundoshi" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Hanfu',
    script: '汉服',
    lang: 'zh',
    aliases: ['hanfu'],
    definition: msg({
      message: `Traditional Han Chinese clothing with flowing robes and wide sleeves.`,
      comment: `Glossary: what the manga term "Hanfu" (Chinese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Qipao',
    script: '旗袍',
    lang: 'zh',
    aliases: ['qipao', 'cheongsam'],
    definition: msg({
      message: `A close-fitting Chinese dress with a high collar and side slits.`,
      comment: `Glossary: what the manga term "Qipao" (Chinese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Kabuki',
    script: '歌舞伎',
    lang: 'ja',
    aliases: ['kabuki'],
    definition: msg({
      message: `Traditional Japanese theatre with stylised acting, bold makeup and lavish costumes.`,
      comment: `Glossary: what the manga term "Kabuki" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Noh',
    script: '能',
    lang: 'ja',
    aliases: ['noh'],
    definition: msg({
      message: `Classical Japanese masked drama with slow, formal movement.`,
      comment: `Glossary: what the manga term "Noh" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Rakugo',
    script: '落語',
    lang: 'ja',
    aliases: ['rakugo'],
    definition: msg({
      message: `Comic storytelling by a single performer kneeling on stage.`,
      comment: `Glossary: what the manga term "Rakugo" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Manzai',
    script: '漫才',
    lang: 'ja',
    aliases: ['manzai'],
    definition: msg({
      message: `Stand-up comedy by a pair: one says silly things, the other corrects them.`,
      comment: `Glossary: what the manga term "Manzai" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Ukiyo-e',
    script: '浮世絵',
    lang: 'ja',
    aliases: ['ukiyo-e', 'ukiyoe'],
    definition: msg({
      message: `Japanese woodblock prints from the 1600s to the 1800s.`,
      comment: `Glossary: what the manga term "Ukiyo-e" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Pachinko',
    script: 'パチンコ',
    lang: 'ja',
    aliases: ['pachinko'],
    definition: msg({
      message: `A pinball-like gambling machine.`,
      comment: `Glossary: what the manga term "Pachinko" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Go',
    script: '碁',
    lang: 'ja',
    aliases: ['go'],
    definition: msg({
      message: `A strategy board game where players place black and white stones to claim territory.`,
      comment: `Glossary: what the manga term "Go" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    tagsOnly: true,
    onlyIn: ['Go'],
  },
  {
    term: 'Kanji',
    script: '漢字',
    lang: 'ja',
    aliases: ['kanji'],
    definition: msg({
      message: `The Chinese characters used in written Japanese.`,
      comment: `Glossary: what the manga term "Kanji" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Furigana',
    script: '振り仮名',
    lang: 'ja',
    aliases: ['furigana'],
    definition: msg({
      message: `Small characters printed beside Chinese characters to show how to read them.`,
      comment: `Glossary: what the manga term "Furigana" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Onsen',
    script: '温泉',
    lang: 'ja',
    aliases: ['onsen', 'onsens'],
    definition: msg({
      message: `A hot spring, or a bathing resort built around one.`,
      comment: `Glossary: what the manga term "Onsen" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Ryokan',
    script: '旅館',
    lang: 'ja',
    aliases: ['ryokan'],
    definition: msg({
      message: `A traditional Japanese inn.`,
      comment: `Glossary: what the manga term "Ryokan" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Izakaya',
    script: '居酒屋',
    lang: 'ja',
    aliases: ['izakaya'],
    definition: msg({
      message: `A casual Japanese pub serving drinks and small dishes.`,
      comment: `Glossary: what the manga term "Izakaya" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Konbini',
    script: 'コンビニ',
    lang: 'ja',
    aliases: ['konbini'],
    definition: msg({
      message: `A Japanese convenience store.`,
      comment: `Glossary: what the manga term "Konbini" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Kotatsu',
    script: 'こたつ',
    lang: 'ja',
    aliases: ['kotatsu'],
    definition: msg({
      message: `A low table with a heater underneath and a blanket over it.`,
      comment: `Glossary: what the manga term "Kotatsu" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Tatami',
    script: '畳',
    lang: 'ja',
    aliases: ['tatami'],
    definition: msg({
      message: `Woven straw floor mats in traditional Japanese rooms.`,
      comment: `Glossary: what the manga term "Tatami" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Bento',
    script: '弁当',
    lang: 'ja',
    aliases: ['bento', 'bentos', 'bentou'],
    definition: msg({
      message: `A packed meal in a box.`,
      comment: `Glossary: what the manga term "Bento" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Soba',
    script: '蕎麦',
    lang: 'ja',
    aliases: ['soba'],
    definition: msg({
      message: `Thin buckwheat noodles.`,
      comment: `Glossary: what the manga term "Soba" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Mochi',
    script: '餅',
    lang: 'ja',
    aliases: ['mochi'],
    definition: msg({
      message: `A chewy cake of pounded rice.`,
      comment: `Glossary: what the manga term "Mochi" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Wagashi',
    script: '和菓子',
    lang: 'ja',
    aliases: ['wagashi'],
    definition: msg({
      message: `Traditional Japanese sweets.`,
      comment: `Glossary: what the manga term "Wagashi" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Seke',
    script: null,
    lang: 'ja',
    aliases: ['seke'],
    definition: msg({
      message: `A man in a male couple who switches between the active and the passive role.`,
      comment: `Glossary: what the manga term "Seke" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Teens Love',
    script: 'ティーンズラブ',
    lang: 'ja',
    aliases: ['teens love', 'teens\' love'],
    definition: msg({
      message: `Romance manga for women with explicit sex, usually between a man and a woman. Despite the name, the leads are mostly adults.`,
      comment: `Glossary: what the manga term "Teens Love" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Oyaji',
    script: '親父',
    lang: 'ja',
    aliases: ['oyaji', 'oyajis'],
    definition: msg({
      message: `A middle-aged man, often gruff or scruffy. Oyaji romance stars one.`,
      comment: `Glossary: what the manga term "Oyaji" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Inseki',
    script: '姻戚',
    lang: 'ja',
    aliases: ['inseki'],
    definition: msg({
      message: `Relatives by marriage, such as in-laws and step-family.`,
      comment: `Glossary: what the manga term "Inseki" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Himejoshi',
    script: '姫女子',
    lang: 'ja',
    aliases: ['himejoshi'],
    definition: msg({
      message: `A woman who is a fan of stories about romance between women.`,
      comment: `Glossary: what the manga term "Himejoshi" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Netorase',
    script: '寝取らせ',
    lang: 'ja',
    aliases: ['netorase'],
    definition: msg({
      message: `A story where a character lets or pushes their partner into sex with someone else.`,
      comment: `Glossary: what the manga term "Netorase" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    explicit: true,
  },
  {
    term: 'Panchira',
    script: 'パンチラ',
    lang: 'ja',
    aliases: ['panchira'],
    definition: msg({
      message: `A glimpse of a character's underwear, usually up a skirt, shown as fan service.`,
      comment: `Glossary: what the manga term "Panchira" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    explicit: true,
  },
  {
    term: 'Nopan',
    script: 'ノーパン',
    lang: 'ja',
    aliases: ['nopan'],
    definition: msg({
      message: `Going without underwear.`,
      comment: `Glossary: what the manga term "Nopan" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    explicit: true,
  },
  {
    term: 'Ashikoki',
    script: '足コキ',
    lang: 'ja',
    aliases: ['ashikoki'],
    definition: msg({
      message: `A sex act using the feet.`,
      comment: `Glossary: what the manga term "Ashikoki" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    explicit: true,
  },
  {
    term: 'Sumata',
    script: '素股',
    lang: 'ja',
    aliases: ['sumata'],
    tagAliases: ['intercrural'],
    definition: msg({
      message: `Rubbing between the thighs as a substitute for penetration.`,
      comment: `Glossary: what the manga term "Sumata" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    explicit: true,
  },
  {
    term: 'Shimaidon',
    script: '姉妹丼',
    lang: 'ja',
    aliases: ['shimaidon'],
    definition: msg({
      message: `Sex with two sisters.`,
      comment: `Glossary: what the manga term "Shimaidon" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    explicit: true,
  },
  {
    term: 'Gokkun',
    script: 'ごっくん',
    lang: 'ja',
    aliases: ['gokkun'],
    definition: msg({
      message: `Swallowing semen.`,
      comment: `Glossary: what the manga term "Gokkun" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    explicit: true,
  },
  {
    term: 'Paipan',
    script: 'パイパン',
    lang: 'ja',
    aliases: ['paipan'],
    definition: msg({
      message: `Shaved or naturally hairless genitals.`,
      comment: `Glossary: what the manga term "Paipan" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    explicit: true,
  },
  {
    term: 'Mesugaki',
    script: 'メスガキ',
    lang: 'ja',
    aliases: ['mesugaki'],
    definition: msg({
      message: `A cheeky, bratty girl who taunts adults, mostly in adult works.`,
      comment: `Glossary: what the manga term "Mesugaki" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    explicit: true,
  },
  {
    term: 'Jjang',
    script: '짱',
    lang: 'ko',
    aliases: ['jjang'],
    definition: msg({
      message: `The toughest fighter and boss of a school or gang. The word means the best.`,
      comment: `Glossary: what the manga term "Jjang" (Korean) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Banchou',
    script: '番長',
    lang: 'ja',
    aliases: ['banchou', 'bancho'],
    definition: msg({
      message: `The boss of the delinquents at a school.`,
      comment: `Glossary: what the manga term "Banchou" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Haraguro',
    script: '腹黒',
    lang: 'ja',
    aliases: ['haraguro'],
    definition: msg({
      message: `A character who seems kind but is scheming underneath. Literally "black belly".`,
      comment: `Glossary: what the manga term "Haraguro" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Hetare',
    script: 'ヘタレ',
    lang: 'ja',
    aliases: ['hetare'],
    definition: msg({
      message: `A spineless, cowardly character who gives up easily.`,
      comment: `Glossary: what the manga term "Hetare" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Yangire',
    script: 'ヤンギレ',
    lang: 'ja',
    aliases: ['yangire'],
    definition: msg({
      message: `A character who seems normal but suddenly snaps into violent rage.`,
      comment: `Glossary: what the manga term "Yangire" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Menhera',
    script: 'メンヘラ',
    lang: 'ja',
    aliases: ['menhera'],
    definition: msg({
      message: `Someone who is emotionally unstable and clingy, usually a young woman.`,
      comment: `Glossary: what the manga term "Menhera" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Jirai-kei',
    script: '地雷系',
    lang: 'ja',
    aliases: ['jirai-kei', 'jiraikei'],
    definition: msg({
      message: `A cute, dark fashion style for girls that hints at emotional instability. Literally "landmine type".`,
      comment: `Glossary: what the manga term "Jirai-kei" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Okama',
    script: 'オカマ',
    lang: 'ja',
    aliases: ['okama'],
    definition: msg({
      message: `An effeminate gay man, or a man who acts feminine. The word can be rude.`,
      comment: `Glossary: what the manga term "Okama" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Kunoichi',
    script: 'くノ一',
    lang: 'ja',
    aliases: ['kunoichi'],
    definition: msg({
      message: `A female ninja.`,
      comment: `Glossary: what the manga term "Kunoichi" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Pettanko',
    script: 'ぺったんこ',
    lang: 'ja',
    aliases: ['pettanko'],
    definition: msg({
      message: `Flat-chested.`,
      comment: `Glossary: what the manga term "Pettanko" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Ahoge',
    script: 'アホ毛',
    lang: 'ja',
    aliases: ['ahoge'],
    definition: msg({
      message: `A single strand of hair sticking up from the head, a common character design trait.`,
      comment: `Glossary: what the manga term "Ahoge" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Dansei-muke',
    script: '男性向け',
    lang: 'ja',
    aliases: ['dansei-muke', 'danseimuke'],
    definition: msg({
      message: `Made for a male audience.`,
      comment: `Glossary: what the manga term "Dansei-muke" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Rofan',
    script: '로판',
    lang: 'ko',
    aliases: ['rofan'],
    definition: msg({
      message: `Romance fantasy: romance in a fantasy world of nobles and palaces, a popular genre in Korean web novels and comics.`,
      comment: `Glossary: what the manga term "Rofan" (Korean) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Baku',
    script: '獏',
    lang: 'ja',
    aliases: ['baku'],
    definition: msg({
      message: `A spirit that eats dreams and nightmares.`,
      comment: `Glossary: what the manga term "Baku" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Heian',
    script: '平安',
    lang: 'ja',
    aliases: ['heian'],
    definition: msg({
      message: `The Heian period (794 to 1185), Japan's classical age of imperial court culture in Kyoto.`,
      comment: `Glossary: what the manga term "Heian" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    proper: true,
    follow: ERA,
  },
  {
    term: 'Kamakura',
    script: '鎌倉',
    lang: 'ja',
    aliases: ['kamakura'],
    definition: msg({
      message: `The Kamakura period (1185 to 1333), when warrior clans first took power from the imperial court.`,
      comment: `Glossary: what the manga term "Kamakura" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    proper: true,
    follow: ERA,
  },
  {
    term: 'Sengoku',
    script: '戦国',
    lang: 'ja',
    aliases: ['sengoku'],
    definition: msg({
      message: `The Warring States period (about 1467 to 1615), a century of civil war between rival lords in Japan.`,
      comment: `Glossary: what the manga term "Sengoku" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    proper: true,
    follow: ERA,
  },
  {
    term: 'Edo',
    script: '江戸',
    lang: 'ja',
    aliases: ['edo'],
    definition: msg({
      message: `The Edo period (1603 to 1868), when Japan was ruled from Edo, now Tokyo, and largely closed to foreigners.`,
      comment: `Glossary: what the manga term "Edo" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    proper: true,
    follow: ERA,
  },
  {
    term: 'Meiji',
    script: '明治',
    lang: 'ja',
    aliases: ['meiji'],
    definition: msg({
      message: `The Meiji era (1868 to 1912), when Japan opened up and rapidly modernised.`,
      comment: `Glossary: what the manga term "Meiji" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    proper: true,
    follow: ERA,
  },
  {
    term: 'Taisho',
    script: '大正',
    lang: 'ja',
    aliases: ['taisho', 'taishou'],
    definition: msg({
      message: `The Taisho era (1912 to 1926), a short period of growing democracy and Western-style city life in Japan.`,
      comment: `Glossary: what the manga term "Taisho" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    proper: true,
    follow: ERA,
  },
  {
    term: 'Showa',
    script: '昭和',
    lang: 'ja',
    aliases: ['showa', 'shouwa'],
    definition: msg({
      message: `The Showa era (1926 to 1989), covering Japan's war years and its postwar boom.`,
      comment: `Glossary: what the manga term "Showa" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    proper: true,
    follow: ERA,
  },
  {
    term: 'Joseon',
    script: '조선',
    lang: 'ko',
    aliases: ['joseon', 'chosun', 'choson'],
    definition: msg({
      message: `The Joseon dynasty (1392 to 1897), Korea's last kingdom.`,
      comment: `Glossary: what the manga term "Joseon" (Korean) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    proper: true,
    follow: ERA,
  },
  {
    term: 'Shinsengumi',
    script: '新選組',
    lang: 'ja',
    aliases: ['shinsengumi'],
    definition: msg({
      message: `A band of swordsmen who policed Kyoto in the 1860s for the military government.`,
      comment: `Glossary: what the manga term "Shinsengumi" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    proper: true,
  },
  {
    term: 'Yoshiwara',
    script: '吉原',
    lang: 'ja',
    aliases: ['yoshiwara'],
    definition: msg({
      message: `The licensed pleasure quarter of old Tokyo.`,
      comment: `Glossary: what the manga term "Yoshiwara" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    proper: true,
  },
  {
    term: 'Kansai',
    script: '関西',
    lang: 'ja',
    aliases: ['kansai'],
    definition: msg({
      message: `The region around Osaka and Kyoto. Its dialect often marks a character as blunt or funny.`,
      comment: `Glossary: what the manga term "Kansai" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    proper: true,
  },
  {
    term: 'Ainu',
    script: 'アイヌ',
    lang: 'ja',
    aliases: ['ainu'],
    definition: msg({
      message: `The Indigenous people of northern Japan.`,
      comment: `Glossary: what the manga term "Ainu" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
    proper: true,
  },
  {
    term: 'Shogi',
    script: '将棋',
    lang: 'ja',
    aliases: ['shogi', 'shougi'],
    definition: msg({
      message: `Japanese chess.`,
      comment: `Glossary: what the manga term "Shogi" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Karuta',
    script: 'かるた',
    lang: 'ja',
    aliases: ['karuta'],
    definition: msg({
      message: `A card game where players race to grab the card matching a poem or phrase read aloud.`,
      comment: `Glossary: what the manga term "Karuta" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Enka',
    script: '演歌',
    lang: 'ja',
    aliases: ['enka'],
    definition: msg({
      message: `A sentimental style of Japanese ballad, popular with older listeners.`,
      comment: `Glossary: what the manga term "Enka" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
  {
    term: 'Yukata',
    script: '浴衣',
    lang: 'ja',
    aliases: ['yukata', 'yukatas'],
    definition: msg({
      message: `A light cotton summer kimono, often worn to festivals.`,
      comment: `Glossary: what the manga term "Yukata" (Japanese) means, shown when hovering it. Keep romanized Japanese, Korean and Chinese words as they are.`,
    }),
  },
]
