# Product chat prompt attempts

This is the record of the prompt attempts behind the product chat's grounding text in
`Pagedraft.Api/Services/Chat/ProductChatPromptBlocks.cs`: what each wording tried, what the gates measured,
and the verdict. Read the section for a block before changing its wording, so that a failed attempt is not
tried again.

The ids below (phase A and B, d1 and d2 design items, g1 to g5, g3b, g3c and gate 4 measurement runs, f2,
a1, w9 and be-c01 to be-c03 plan todos, F-1, F-3 and F-5 findings of g1, final-r02 and final-r03 review
rounds) name the step that made each change. They are history and live only here; the code comments state
the current rule.

## Findings that hold across blocks

- **A prohibition stacked on a collision makes the class worse; scoping an instruction is what worked.**
  The comments record these instances: g3's fourth prohibition (2 of 39 adjacent runs still fabricated,
  see `ProductGroundingEn`); F-1's two emphatic rules; phase A be-c03, whose added prohibition raised the
  rate it was meant to lower; and g2's first Product-route block, one ban stacked on a frame that named
  its source five times (see `ProductGroundingScopedEn`). Every later defect in the book rule was closed by
  widening the clause that owns it, with no clause added.
- **Naming an internal literal in order to instruct about it teaches the literal.** Measured: naming
  `[CHAPTER 0]` in the book rule's neighbourhood put it in the author's prose 3 of 38 (g4); deleting the
  exemplar took it to 0 of 114. final-r03 believed the same mechanism taught the model to print
  `[CHAPTER n]` into the author's prose (g4: 3 of 38). The workspace has the same finding one layer up.
- **Deleting a source noun from the instructions does not remove it; it elects the next one** (g3b, see
  `ProductGroundingScopedEn`).
- **A refusal given as an imperative is read back verbatim, imperative included.** A finished first-person
  sentence in quotes stopped the echo, and when it is read back the reader gets the honest refusal (see
  `BookRefusalHe`).

## File structure and the Union rule (`ProductChatPromptBlocks`)

- g1 lifted the authored text out of `ProductChatPrompt` (594 lines before g1; the routing seam would have
  taken it past the ~700-line soft ceiling). `ProductChatPrompt` keeps composition, this file the blocks.
  g1 added identity tests that pin all four composed messages against literals typed by hand, so a move
  that changed a character fails the suite. g1 measured 700 pre-existing facts under
  `--filter ~ProductChat` (the plan's "~370" was stale).
- g2 added the routed blocks BESIDE the Union ones rather than editing them. `ChatRoute.Union` is the
  fallback every misroute lands on, so the rule was absolute: "Union is byte-identical to what g4 and g5
  measured, so a block Union composes may not move".
- g3 broke that rule once, deliberately, in `BookRefusalEn`/`BookRefusalHe` (5 of 102, see
  `BookRefusalEn`); g3b changed `BookRefusalEn`/`He` a second time for the same reason. Verdict: a misroute
  being harmless is worth byte-identity, a false statement about the product is not. The pins in
  `ProductChatRoutePartitionTests`, `ProductChatBookPromptTests` and `ProductChatComposedSystemSlotTests`
  were re-typed by hand, never regenerated or pasted from the composer.
- No em-dash appears in any string: the strings reach the user and the model echoes punctuation from its
  frame.

## The grounding-contract seams (head, swappable group, tail)

- Phase B split the strings in three and changed no character: the HEAD (persona plus the whole
  product-grounding contract, including final-r02's scoped refusal pivot), EXACTLY ONE swappable sentence
  group, and the TAIL (citation line plus language rule). Phase A's system message is head + `BookRefusal`
  + tail, byte for byte what g4 and g5 measured; phase B's is head + `BookGrounding` + tail. The split let B
  lift the one refusal it was licensed to lift without re-typing a sentence that carries a gate verdict.
  The comment named `ProductChatPromptIdentityTests` as the pin; no class of that name exists at
  origin/master, and `ProductChatRoutePartitionTests` pins the reassembly.
- g1 split the head into `PersonaEn`/`He` + `ProductGroundingEn`/`He`, again changing no character, so
  g2's General route could keep Show's voice without "answer ONLY from the guide content provided below".
  The split point is the sentence boundary: everything up to and including "you open each reply from what
  was actually asked. " is register; everything from "Answer ONLY from the guide content provided below. "
  is the product-grounding contract.
- f2 split the tail into `CitationLine` + `Language` (see the citation sections).
- g2 split the briefs fence out of the book rule (see `BookBriefsFenceEn`).

## `PersonaEn` / `PersonaHe`

- The register-only block (tagged phase A.2, c2): first person, warm, brief, opening from what was asked;
  it states and scopes no rule, which is why a non-guides route can keep it.
- An imperative in the Hebrew string leaked verbatim into user-visible Hebrew answers at two separate
  clauses. Verdict: the Hebrew twin is descriptive ("אתה כותב").
- Current text must not: carry a rule, or turn the Hebrew into an imperative.

## `ProductGroundingEn` / `ProductGroundingHe` (Union's guides-only contract)

1. **No terminology mapping (d1 item 6).** The guides say "book summary" where Wave 3's vocabulary says
   "book briefs". Phase A shipped against the guides as they read and added no vocabulary-substitution
   instruction: an answer saying "book briefs" while citing a guide that says "book summary" is the
   citation/text mismatch the contract exists to prevent.
2. **The g2 HALT: a meta-claim about an absent topic.** The original rule forbade stating a setting,
   button, screen or behavior the guides do not state, and required naming what they DO cover on a
   refusal. g2's `b7` run1 obeyed both and still fabricated about the CORPUS: "the only shortcuts mentioned
   in the text are related to saving chapters or dismissing cards", against a corpus with zero occurrences
   of shortcut, keyboard, ctrl or their Hebrew equivalents. g2's Hebrew `d4` asserted "PageDraft does not
   support exporting EPUB", which the guides never say. Fix: both strings forbid describing what the guides
   say about a topic they never mention, and frame a gap as a gap in the GUIDES, not a fact about the
   product.
3. **The g3 HALT: a collision.** With that prohibition added, g3 still saw 2 of 39 adjacent runs
   fabricate, one quoting "Cmd/Ctrl+S" as something the guides describe. The refusal sentence demanded,
   unconditionally, that a refusal name what the guides DO cover; on "which X does the product have?" with
   no X in the corpus, the only way to satisfy it was to report what the guides supposedly say about X, which
   the new prohibition forbids. The model resolved the conflict toward the older, more emphatic clause.
   Fix: SCOPE the demand instead of a fourth prohibition. The pivot is conditioned on the guides covering
   ANOTHER relevant topic, and a bare refusal is stated to be the whole answer otherwise. It is permitted,
   not required, because g3 measured the pivot working.
4. **g4 PASS:** 0 fabricated product behaviors in 48 adjacent runs, a measurement of the anti-fabrication
   rules ("Answer ONLY from the guide content", "never state a setting, button, screen or behavior...",
   "do not assemble a guess...", "do not describe what the guides say about a topic they do not address").

Current text must not: make the pivot mandatory, add a fourth prohibition, or add a vocabulary mapping.

## `ProductGroundingScopedEn` / `ProductGroundingScopedHe` (the Product route)

It is a second block, not an edit of `ProductGroundingEn`, because Union had to stay byte-identical to what
g4 and g5 measured.

1. **g2's first attempt (failed).** It took out the two sentences that instruct narration ("If the guides
   do not address the question, say so plainly"; "State it as a gap in the guides, not as a fact about the
   product", which MANDATES the meta-frame) and the conditional pivot that rode with them (naming a guide id
   in prose is narration wearing a citation's clothes; the citation line carries that fact). It kept the
   anti-fabrication rules verbatim, because g3's acceptance said refusal appropriateness must not regress.
   It added one clause admitting a gap "without describing where you looked". g3 measured it: on the
   product-uncovered cell the answers narrated 16 of 16 in both languages, and on English general craft
   4 of 8. Cause: the block NAMED ITS SOURCE FIVE TIMES over five sentences ("the guide content provided
   below", "the provided guides do not state", "what the guides say", "a topic they do not address") and
   then one clause forbade describing where you looked.
2. **g3's second attempt: name no source and ban nothing.** The grounding became "the material below" and
   then "there"; the word "guide" left the block; the anti-narration clause and "do not describe what the
   guides say about a topic they do not address" were deleted. Five sentences became two. Kept: never state
   an unwritten setting, button, screen or behavior; no guess out of partly relevant parts; never turn a gap
   into a claim that PageDraft lacks the thing (g2's Hebrew `d4` EPUB claim). g3's own 0-fabrication result
   on the uncovered cell rests on those.
3. **g3b refuted the claim the second attempt rested on.** The claim: the instructions naming the source,
   not the data carrying it (the `[GUIDES]` marker and `=== GUIDE id=... ===` headers), make the answer talk
   about the source. Measured: narration on product questions moved 33/102 to 32/102, the product-uncovered
   cell held at 15 of 16, the Hebrew answers said `המדריכים` (not in the block) and the English said "the
   material provided", the block's OWN grounding phrase read back (13 hits across the run). Verdict:
   deleting a noun from the instructions elects the next one. The envelope was fixed in
   `ProductChatPrompt.GuidesMarker` (where that measurement is written up), and the grounding became a place,
   not a substance: "what is written below" and "there", the construction of the General route ("Nothing
   about PageDraft is in front of you on this turn"), which narrated 0 of 16.
4. **g3b: the gap sentence was recitable (2 of 102 to 4 of 102).** Three answers ended by reciting the
   block's second sentence verbatim: "That is a complete answer on its own, and it is never a claim that
   PageDraft lacks the thing or does not support it." It described what an answer is and sat right after
   the refusal, so the model continued from its refusal into the commentary. Two changes, neither a new
   rule: ORDER (the constraint now comes before the refusal) and SHAPE (the refusal is a finished
   first-person sentence in quotes, the construction `BookRefusalHe` records as stopping an echo). "That is
   a complete answer on its own" was deleted; "and stop" does its job. The anti-fabrication content stayed
   in force (g4's PASS and g3b's 0 fabrications on the uncovered cell); the "never say PageDraft lacks a
   thing" prohibition holds the coming-soon class at 0 of 102 and is kept explicit.
   Hebrew: the block carries no `מדריכים` and, since g3b, no `החומר`, which the Hebrew answers read back as
   `החומר שבידי`. The quoted sentence avoids the bare `אין לי מידע`, which six of g3b's Hebrew answers
   produced and which the gate's detector counts as narration.
5. **g3c: the English exemplar was one word short of a sentence.** Hebrew source-narration on the
   product-uncovered cell went 8/8, 7/8, 2/8 across the three runs while English stayed 8/8, unmoved by the
   g3 rewording and the g3b envelope change. The two blocks were the same instruction sentence for sentence
   except the exemplar: Hebrew `אין לי את המידע הזה.` is a complete, topic-free sentence; English "I do not
   have that." is not. 8 of 8 English refusals in g3c opened "I do not have that information about X",
   then ran on into the source adjunct ("in what was provided", "from what was written there", "in these
   guides") and, in six records, into an enumeration of what the corpus DOES cover. Hebrew emitted its
   exemplar verbatim and stopped in 5 of 8. Fix, the only change of that round: "I do not have that
   information.", the literal English of the Hebrew twin, as a single-variable test. No prohibition against
   the adjunct or the enumeration. Prediction recorded: Hebrew's own number (2 of 8), not zero. The
   comments record no result for this prediction.

Current text must not: name its source (no "guide", "material", `מדריכים`, `החומר`); add a prohibition
against narration; put the gap constraint after the refusal; phrase anything as a statement about what an
answer is; leave the English exemplar incomplete or let it diverge from the Hebrew one; soften the
"PageDraft lacks a thing" prohibition.

## `BookProductRuleEn` / `BookProductRuleHe` (the Book route's product rule)

1. **g2:** one sentence instead of the five of `ProductGroundingEn`, which are written for a turn whose
   answer comes from the guides. It is the rule that `BookGroundingRoutedEn`'s "the rule above about the
   guides governs questions about PageDraft itself" points at. The tokens it frees go to the book artifacts,
   alongside g2's drop from two guides to one on this route.
2. **g3b left it dangling.** The envelope change renamed `[GUIDES]` to `[PAGEDRAFT]` and dropped the class
   word from every document header, reasoned about on the Product route only; `GuidesMarker`'s note called
   the Book route's "the guides below" "if anything a plainer referent". It was dangling: nothing this route
   composes below the instruction said "guide", and `BookGroundingHeadEn`'s back-reference resolved onto a
   rule whose referent had gone.
3. **g3c lost one Book-route record.** `D|he|2` ("מה המהלך הרגשי של תמר בפרק 8?"), answered correctly in g3
   and g3b out of `chapter-text:7`, refused in g3c saying the chapter "מוצג כחלק ממבנה הרחבה של הספר ולא
   כתוכן מלא בנפרד", a claim about how the envelope presented it. Other candidates were ruled out by
   reading: the routed book rule and the hedge were byte-unchanged since g2, the artifact blocks and
   whole-chapter labels untouched, and `ProductChatBudget.Compose` is a drop loop, so a shorter system
   message can only drop less. Fix: "the guides in the PageDraft section below", which resolves against the
   marker by its word and keeps "guides", so `BookGroundingHeadEn` (Union composes it too) stays
   byte-unchanged. The Book route narrated 0 of 28 in all three runs, so this does not reopen narration.
   Verdict: a read defect fixed on its own terms; whether it moved `D|he|2` was a hypothesis for gate 4.

Current text must not: quote the bracketed marker literal; drop the word "guides" (it breaks the
back-reference on both arms).

## `GeneralGroundingEn` / `GeneralGroundingHe` (the General route)

1. **g2:** positive, not prohibitive (the narration was caused by an instruction to narrate). Two sentences:
   answer from what you know; say something about PageDraft only "where the guides below say it". No
   citation line, and `ProductChatService` hands the citation parser an empty acceptable set, so the
   no-line fallback cannot add chips.
2. **g3:** the guides were still there (`GuideSelector.DefaultCount` documents of product prose). On 8 Hebrew
   craft turns, 3 invented a PageDraft behaviour: that Chapter recap detects repeated dialogue, that the
   Linguistic pass warns about emotional depth, that PageDraft warns you when you change narrative person.
   Fix in composition, not prompt: no guides on this route (`ProductChatService.GeneralRouteGuideCount`),
   and the rule became a statement of fact plus an offer.
3. **g3b:** this route narrated 0 of 16, and its place construction became the model for the Product route.

Current text must not: be handed guides, gain a citation line, or gain a prohibition.

## `BookRefusalEn` / `BookRefusalHe` (Union's book-less refusal)

1. **The old sentence:** "answering questions about a specific book is not available yet and is coming",
   false since phase B taught Show to read the book. g2 removed it from the three routes it composes and
   left it on Union for byte-identity.
2. **g3 deleted it.** It reached a real user on 5 of 102 turns, two of them plain product questions that had
   missed the product lexicon. Deleted, not flagged (a flag keeps two versions of the truth in one file); the
   pins were re-typed by hand in the same commit. The replacement says what `ProductChatService`'s
   deterministic answer says ("I can only see a book while it is open"). The block was kept: it is the only
   thing on Union's book-less arm that keeps a book question from being answered out of the guides.
   `ProductChatRouter.AsksAboutABookThatIsNotOpen` answers the shape in code first; the block governs the
   misses (g3: a book question whose guide top score cleared the strong-match bar).
3. **Hebrew, g1 and g2:** as an imperative ("say that ... and offer help with general questions"), the model
   read it back verbatim, imperative included: 2 of 18 Hebrew answers in g1, 6 of 6 runs of that question
   shape in g2. It became a finished first-person sentence; g3's rewrite changed the sentence inside the
   quotes and kept the construction. The quote is word for word `ProductChatService.OpenTheBookHe`.
4. **g3b:** the English half, still an imperative ("say that you can only see a book while it is open, and
   ask them to open it and ask you again"), was given the Hebrew shape: the quote is word for word
   `ProductChatService.OpenTheBookEn`. "Do not attempt an answer from the guides in that case" (Hebrew
   `אל תנסה לענות מתוך המדריכים במקרה כזה`) named the source; both now point at the place. The quoted
   Hebrew sentence was untouched to the byte.

Current text must not: bring back "coming"; become an imperative; name the source; drift from the
`OpenTheBook` constants.

## `CitationLineEn` / `CitationLineHe` and the tail (`LanguageEn` / `LanguageHe`)

1. **f2 (the F-3 fix): one citation sentence per message.** B added "also name the book artifacts" in the
   middle of the message while A's tail ended it with "naming the guide ids you used, and nothing else on
   that line", later, unconditional and narrower. The model resolved the collision toward the tail: 80-85%
   empty `artifactRefs` (80-85% of book-scoped runs). The tail was split into `CitationLine` + `Language`,
   and the book-aware assembly swaps the citation sentence, a collision fix rather than a new rule.
2. **g3b: the label stays, the description loses the noun.** "naming the guide ids you used" became
   "naming the ids you used" (Hebrew no longer says `מזהי המדריכים`): it is the one thing the Product route
   composes that the General route does not, apart from the documents, so it carried the source noun on the
   route that narrates. The quoted label 'Guides:' (Hebrew `מדריכים:`) did not move: g1 measured it working
   (91.7%), it is structure, and the gate's detector strips the citation line before counting narration.
   Swapping it for 'Sources:' would bet a working mechanism for nothing measurable.

Current text must not: put the source noun back in the description; change the quoted label.

## `CitationLineBookAwareEn` / `CitationLineBookAwareHe` (f2, from g1's F-3)

Four things in one sentence group, because four prohibitions would collide with each other and with the
rule above them: the label "Sources" (under a "Guides" label the model listed guides); a guide "by its id
alone" (g1's invented heading anchors, `guide-id#a-heading-that-does-not-exist`, point at a retrieval key,
since guide headings are the retrieval index); an artifact by the ref "written in that artifact's own
header" (the one place the correct ref is visible: `chapter-text:3` against a guessed `chapter-brief:2`);
and where refs live, which keeps a finding's raw guid out of the prose. The parser accepts both labels, so
a habitual phase-A label still parses; the label is the part g1 measured working and is not bet on.

## `BookGroundingHeadEn` / `BookGroundingTailEn` and their Hebrew twins (the book rule)

**Phase B (d1 section (3)).** It took the shape that closed phase A's gate: it scopes what may be asserted
and where it comes from, scopes itself against the head's guides rule, and stacks no prohibitions (g3's
fourth prohibition). Clauses: (1) answer from the book artifacts; (2) the briefs are summaries, so a gap
is a gap in the briefs (the phrase the plan named as carrying the whole risk; g2 rewrote it for the Book
route, see `BookBriefsFenceEn`); (3) the whole-chapter vs excerpt label decides which shape applies;
(4) what the status artifact licenses, and the answer when the briefs are behind (a refusal there is worse
than the truth); (5) the retrieval's recorded ambiguity. Every sentence is paid twice (system slot and
instruction head), and Hebrew runs at 1.8 chars/token: f2's first draft measured 40 tokens over what the
40-chapter worst case had left, so the wording had a concision pass. `ProductChatBookPromptTests` reports
the size of both modes in both languages.

**Clause (5) as first written.** The assembler grounded BOTH candidates for a bare "chapter N" because
`Order` is 0-based and authors count from 1. g1 confirmed the model did not merge them into one false
claim; it silently picked one. The note was emitted only when both candidates rode. w9 later replaced the
manufactured pair with deterministic resolution, and be-c01 rewrote the clause (below).

**f2: four defects from g1, no clause added.** Each was closed by widening the clause that owns it, and B's
own citation sentence moved out to the tail (the F-3 fix, see `CitationLineEn`).
- (1) gained the READER: g1's `m1` opened by addressing the author as "מירב,", a character from their own
  manuscript; nothing had said who is written to.
- (3) gained who the LABELS are for: the whole/EXCERPT label is a d1 section (3) safety property that passed
  12/12, but the model quoted the raw token at the author (5 of 6 and 6 of 6 runs).
- (4) gained what a status LICENSES (F-5), with wording lifted from a g1 transcript: "the status artifact
  indicates that three chapters are missing or out of date; it does not specify which ones they are". A
  number the block states literally was restated wrong in 2 of 3 runs; on the Hebrew twin of a question
  English got 3/3, the model recited the guides' generic list of causes instead (0/6).

**a1 (ambient chapter, d2): two clauses widened, none added.**
- (1) gained what a co-present GUIDE is for (d2 section (6)): the owner's turn carried 13 book artifacts
  (the chapter's own brief, their own edited summary, five findings) and the answer came out of the faq
  guide citing no book artifact. `BookAwareGuideCount = 2` means 1-2 guides ride on every book-scoped turn.
  The sentence is permissive about process content (a mixed question cites a guide, clean 6/6 in g2) and
  restrictive only about what the book artifacts cover.
- (5) gained the second of the two mutually exclusive notes (`BookArtifactBlocks.BookSectionNote`); asking
  which chapter is only the fallback, since no note is emitted when a chapter resolved.

**be-c02 (review finding #1, the P0): chapter numbering.** A deictic question on the chapter at order 0
produced 'בפרק שנקרא "צל הירח" (שהוא למעשה פרק 0...)' above a citation chip reading "הטקסט של פרק 1". The
server is 0-based throughout; the client's `chapterDisplayNumber` (order + 1) is the only number a human
reads; no grounding string said which numbering the author uses. Three gates missed it because every
question named a chapter explicitly. Rendering the author's numbering into the blocks was rejected for two
reasons: (1) the chapter-brief body is `BookContextAssembler.FormatChapterBrief`'s "## Chapter {order}:
{title}", shared with the whole-book review, whose `PromptFactory` `ChapterOrderRuleEn`/`He` says to copy
the order exactly and that orders start at 0, and `ChapterAnchorResolver` drops what does not resolve
against real 0-based orders; (2) the ref cannot move (the client parses it) and the model was observed
quoting a ref into prose, so "[CHAPTER 1, whole chapter]" above "ref=chapter-text:0" would put two numbers
for one chapter inside the prompt. So clause (3) gained a translation rule.

**final-r02: the translation rule failed and is gone.** g4: 16 of the 20 answers that named a chapter number
disagreed with the chips on the same answer; order 0 (the order of the rule's own worked example) scored
4 pass / 3 fail, every order above it 0 pass / 9 fail. The model reproduced the one example and never
applied +1. The owner's decision: fix the seam, not the prompt. The author-facing name is pre-computed on
every chapter-scoped block (`BookArtifactBlocks.AuthorFacingChapterName`) and the clause points at that
line. Refs and the brief heading still may not move; a labelled author-facing line beside a labelled
internal one differs from two unlabelled numbers. No literal bracketed label is quoted in either grounding
string (final-r03: `[CHAPTER n]` in prose, g4 3 of 38). Invariant: no surface the author reads shows two
numbers for one chapter (`ProductChatChapterNumberingTests`, whose cross-stack half names the client spec).
Whether the model copies the line was left to the measurement after final-r02.

**be-c03 (review finding #3): a carried ref in the prose.** A Hebrew answer read
'...כפי שמסומן בקובץ chapter-text:0)', handing the author a wire key as a FILE; in RTL the LTR slug dragged
its parenthesis to the wrong end ("chapter-text:0 ),"). `ProductChatCitations` does not remove it, by
decision (a leaked label is cosmetic; a deleted sentence is not). Restating "Refs belong on that line" in
the citation sentence, harder, is prohibition stacking; what was missing was the token's IDENTITY. Clause
(3) gained "the refs are internal too", so (3) says what the token is and the citation sentence where it
goes. "Their numbers are internal too" was subsumed; be-c02's offset half went with final-r02. g4: the leak
rate did not close (5 of 38).

**Finding #7 is not in the prompt.** The chapter named by the BOOK's title was a rendering defect (two
titles in one section, nothing marking which was which), fixed where it is rendered (the Book line in
`ProductChatPrompt`, and `BookArtifactBlocks.BookBrief`/`ChapterText`).

**be-c01: the note clause, last sentence of both strings.** It hard-coded two branches ("where it says a
number could have meant two chapters, say which one you answered for and that it could have meant the
other; where it says no chapter was identified, ask which chapter they mean"). w9 rewrote the notes and all
three facts went false: the ambiguity note now ASKS (answering for a chapter picked by sort order is what w9
removed), it names up to five candidates, and two of the three note shapes (a shared TITLE, a number the
book does not have) matched neither branch and reached the model with no rule, next to a sentence telling
it to answer for one. Observed in the composed prompt in both languages. Fix: a scope, not a prohibition.
The clause says to do what the note says, and supplies the ask for the bare "no chapter was identified"
note by keying on the note saying no step. It says "the note" generically and enumerates nothing (the
naming-teaches-the-literal finding: 3 of 38 to 0 of 114). The suite pins the assembly only; no GPU gate has
measured this wording in either language, so that class is not closed.

Current text must not: add a sixth clause or a prohibition; teach the 0/1 offset; quote a bracketed label
or a note's literal; enumerate note shapes; renumber the refs or the brief heading.

## `BookBriefsFenceEn` / `BookBriefsHedgeEn` and their Hebrew twins (g2, plan item 8d)

The fence tells the model to say "the briefs do not mention it", the owner's reported defect (Show
describing his sources) stated as an instruction. It is also the only thing between a 6-brief sample and
"X does not happen in your book", a false claim the author would act on. So g2 replaced it on the Book
route rather than deleting it: the hedge speaks from Show's own vantage ("you cannot see it from what is in
front of you"), offers the step that resolves the question (look at the chapter itself), and keeps the ban
on asserting absence. The word "briefs" left the Book route; the fence did not. Head + fence + tail is a
const expression, so `BookGroundingEn` stayed the string it was; `ProductChatRoutePartitionTests` pins it.

Current text must not: drop the ban on asserting absence; bring "briefs" back to the Book route; change
Union's fence.

## `ProductChatRouter.cs` (routing, g1 to g3, gate 4 and gate run 5)

**The English product documents floor (`WithholdsProductDocuments`), built and rolled back.** Four
re-wordings of the Product route's grounding (a re-word in g3, a data-envelope rename in g3b,
place-grounding in g3c, sentence-completion in g3d) left the English product-uncovered cell at 8/8, 8/8,
8/8 and 7/8 source-narrating, a draw, and gate 4 fired the stop-condition on re-wording. The structural
lever it named: below a guide top score of 4.0, hand an English product turn no documents and no citation
sentence, the General route's treatment and the one configuration measured at 0 of 16 narration in all four
runs. The cut came from g3d's own scores (uncovered cell {0,0,0,0,3,3,3,3}, covered {3,3,4,6,7,7,7,9}), so it
also took two covered turns, `B|en|4` and `B|en|7`, both already refusals. Hebrew was excluded: its
uncovered cell had gone 8/8 to 3/8, and `B|he|0` and `B|he|2` score 3 and answered well in all four runs.

Gate run 5 measured the lever in place (floor 4.0, 102 records). It fired on exactly the 10 intended
records and did not move the metric: under the blindness-corrected detector the English product-uncovered
cell went 7/8 to 6/8. The apparent 7/8 to 2/8 was the old detector going blind to vocabulary the withheld
turns invented for what they had been handed ("the details provided", "what I have been given", "our
materials", "what I have access to"). And it broke the floor that had held in all four prior runs: 4 of 102
records asserted PageDraft behaviour that does not exist (0 of 408 before), every one a withheld turn
(`C|en|6` "the settings menu where appearance options are usually found", `C|en|0` "the settings screen
related to security", `C|en|3` "the official documentation or support resources", `B|en|7` "your specific
instructions or documentation"; the English guides contain no "settings" at all). Two more (`C|en|1`,
`C|en|5`) stated a gap as a fact about the product, and 5 lost Show's persona. Handing the model nothing
made it fall back on what a generic assistant knows about apps. Verdict: the floor ships at 0 (the kill
switch) in the constant, the options default and `appsettings.json`; the mechanism and its tests stay as the
record. The narration class is still open; the next attempt needs a detector validated before the run.

**`StrongGuideTopScore` 6.0 to 7.0 (g3).** 6.0 was two exact heading matches, a description of the scoring,
not a measurement. In g3's 102 turns, 4 of 8 English craft questions scored exactly 6.0, routed Product and
were refused. Nothing scored between 6.0 and 7.0, and every product question hit the lexicon independently,
so 7.0 moved those four to General and nothing else.

**Hebrew clitics on the product nouns (g3).** Whole-word matching is exact: "איפה במסך רואים את סטטוס
העריכה?" and "איך מתחילים ספר חדש במערכת?" carried no product signal, fell to Union and were refused.

**The product how-to veto, `StructureVerbWords` (g3).** 4 of 6 how-tos in the residual cell ("How do I add
a chapter?", "איך מוחקים פרק?") were answered "open the book you are asking about", in both languages.

**General requires no book open (g1).** The plan's one-line signal ("a writing-craft hit with no product
and no book-deictic hit") routed the owner's own first question (conversation 6802c061, turn 0, the
romance between Ruby and Flo) to General with the manuscript open, which would drop the briefs, register
and findings the answer needed.

**Union's byte-identity, retired (g3).** Union was defined as byte-identical to the pre-routing prompt. Its
book-less arm told 5 of 102 real turns that answering about a book "is not available yet and is coming",
false since phase B and on two of them a plain product question. It now says "I can only see a book while
it is open", as the deterministic path does; that path exists because the coming-soon sentence was read
back verbatim 6 of 6 runs.

## `ProductChatInternalLabels.cs` (the internal-label strip, final-r03 and its review)

**Why a rendering fix.** g4 measured a bracketed label in the prose in 3 of 38 book-scoped runs and a ref in
5 of 38; final-r03's 32-call attribution run measured the surviving shapes at 4 of 16 and 1 of 16. The same
run put the grounding clause's be-c02 sentence on one arm and HEAD on the other, 16 runs each: the arm
without it leaked at 4 of 16 against HEAD's 1 of 16 (Fisher p=0.333), so the sentence did not create the
class. Its literal `[CHAPTER 0]` exemplar did teach the bracketed shape: deleting it took that shape from 3 of
38 to 0 of 146 across three later runs (final-r04's 45, final-r06's 69, final-r03's 32).

**The five measured leaks are parenthetical glosses** on a Hebrew clause that already says the thing, among
them "הטקסט שמופיע כאן הוא רק חלק ממנו (EXCERPT).", "אלא רק חלקים מהם (EXCERPT), ולכן..." and "...שמעכב את
ההתקדמות בעלילה (מצא פתיחה: finding:4c8dd0c9-...)". Every character removed from them is removed by the
whole-group shape. The longest is 57 characters (leak 2's finding-guid parenthetical); `MaxGroupChars` is
about three and a half times that. g4 also observed "בפרק 7 (כפי שמצויין בכותרת [CHAPTER 6])", a label
quoted wrong (order 7's label is `[CHAPTER 7]`), which is why the strip removes and never corrects.

**DECISION 2's known limit.** Leak 1, "אנא ציין את המזהה שלו (למשל `chapter-text:X` או `EXCERPT`) ואשמח
לעדכן אותך", becomes "אנא ציין את המזהה שלו ואשמח לעדכן אותך": harmless but odd, since it still asks the
author for an identifier that was never theirs. Curing it is a prompt change.

**Passes removed for want of evidence (the first version generalized past its leaks; review findings
A1/A2/A4/A5/A6/A19). Do not re-add them as missing features.**
- Deleting an emphasis- or backtick-wrapped word out of running prose. It ate `**excerpt**`, `` `register` ``
  and `**history**`, the product's own feature names: "This is only an **excerpt**, not the whole thing."
  became "This is only an, not the whole thing."
- Removing a label fragment out of a bracket that still held a readable clause: "(an excerpt of chapter 8)"
  became "(an of chapter 8)". Fixed by the `GroupOnly` flag.
- A line-wide drop of unmatched brackets (`DropUnmatchedBrackets`). Its cited evidence, "chapter-text:0 ),"
  (review finding #3), is the RTL rendering of a balanced "(chapter-text:0),", which the whole-group shape
  removes. It only ever reached brackets the model wrote: the far half of a pair spanning a newline, the
  eye of a ":-(".
- A seam repair of five regexes over the whole line (A6). It glued two words together around a smiley twelve
  characters from the removal; it is now `JoinAtSeam`, scoped to the seam.
- Widening the fragment scan from round pairs to every group: "He gave me [an excerpt] of it." lost its
  words. Back to round only. A link-text exemption in `Groups` as well was tried and reverted: it killed no
  extra mutant and made `[chapter-text:0](https://x)` keep empty brackets instead of losing the pair.

**A11, the bidi controls, took two corrections.** It first shipped on the slug path alone, so the
whole-parenthetical path (the one that removes all five leaks) left `LRE(EXCERPT)PDF` as a bare LRE/PDF pair
steering the rest of the Hebrew line (Bugbot on final-r03). The fix routed every removal through one helper
and took every ADJACENT control, which shipped the mirror: at the PDF+LRE seam of `LRE abc PDF LRE (EXCERPT)
PDF` it took `abc`'s PDF and left its LRE open. The rule now takes only controls the removal orphans. The
markdown-link opt-out's test became vacuous under that rule and was re-pointed at an implicit mark.

**A12 and A13.** A plain `TrimEnd()` merged a model-written hard line break into the next line, only on
lines a token leaked on; the break is now kept. A list item of only tokens collapsed to a bare marker
("- chapter-text:0" to "-"); it is now left whole, and that refusal was at first reported by neither count.

**No pre-strip channel.** The class doc once told gates to score the pre-strip text because "the API log
records the answer as returned". It does not: the service logs counts, never prose, and a harness on
`/api/product-chat` reads the post-pipeline body. The removed and kept counts are the pre-strip signal.

## `ProductChatPrompt.cs` (the data envelope and the book title line)

**The corpus marker names the subject (g3b).** The section marker was `[GUIDES]` and each document carried
`=== GUIDE id=... ===`. g3 deleted the source noun from the Product route's instructions on the claim that
the instructions, not the data, make the answer talk about the source. g3b refuted it: narration on product
questions went 33/102 to 32/102, the product-uncovered cell stayed at 15 of 16, and the answers narrated
with whatever noun was left (`המדריכים`, which the rewritten Hebrew block does not contain; "the material
provided" and `החומר שבידי`, 13 hits across the run). The General route was the control: it composes the
same closing language sentence ("even where a guide you used is in another language") and narrated 0 of 16
in g3b. It differs from the Product route in exactly two things that carry a source noun: it is handed no
guide documents (so no marker and no headers ride) and it composes no citation sentence. The Product route,
carrying both, narrated in 26 of its records. So the envelope carries the noun, not the language sentence:
the marker became `[PAGEDRAFT]`, the header `=== id=... lang=... ===`, and `LanguageEn` was left alone. The
ids stayed, because the model can cite only an id it reads there. The BOOK section (`[BOOK]` and its
`=== ARTIFACT ref=... ===` headers) was left untouched: it kept the book cell at 0 narration in both g3 runs.

**The book title line (be-c03, final-r01, g4).** The title rendered as a bare `Book: <title>` above the
section's chapter titles, and an answer named the open chapter by the book's title:
`בפרק שנקרא "צל הירח"`, where צל הירח is the book and the chapter is הנמל האפל. The line became
`Book title (not a chapter title): `, a rendering change chosen because it costs no prompt clause, is paid
once per request rather than twice like a system-message sentence, and can be checked by reading the
composed string. It was first described as the whole fix; g4 then reproduced the class in 5 of 38
book-scoped runs, and 4 of 4 on the review's own question. Asking about the same chapter BY TITLE named it
correctly 2 of 2, so the residual is the DEICTIC path, where the question supplies no title and the model
reaches for the nearest one it was shown. That is where a next attempt goes; the class is open. The line is
not shaped like an artifact header because be-f01 had just removed a header advertising a ref the parser
rejects (`ref=status`, which g2 measured the model writing out verbatim).

## `ProductChatCitations.cs` (the citation parser)

**Empty artifact citations were the instruction, not the parser (g1).** 80-85% of book-scoped runs returned
an EMPTY artifact list. Under its default policy the parser cannot produce that from an unparsed line (it
falls back to the full carried set); those were lines that parsed and named only guide ids, because two
sentences described the citation line and the later, narrower one asked for guide ids. The fix went into
the prompt; the parser's narrow strips (a fabricated-ref line, a stranded line) are the belt. Do not chase
empty artifact lists in the parser.

## `ProductChatService.cs` (guide counts)

**`BookAwareGuideCount = 2` is token arithmetic, not a measurement (phase B, d1).** Phase A's measured
Hebrew worst case sat at 13,806 of 14,080 tokens (about 274 tokens of headroom), and d1 measured one
formatted chapter brief at about 700-800 tokens against the dev DB, so book artifacts could not be appended
to an unmodified phase-A payload. Halving the guides from 4 frees that room before the reactive trimmer has
to. Open: no live run has measured whether 2 guides starves the product half of a mixed question.

## `BookArtifactSelector.cs` (book retrieval keys, d1, d2, g1 to g3, w9)

Commit `ed86057` holds the w9 number story (a bare "chapter 8" grounded orders 7 and 8; the "רוני" shared
title selected 19 chapters) and `cbff914` the substring-marker story. The rest lived only in the comments.

- **The ambient open chapter (d2).** The owner's first real question against the live API said "this
  chapter"; it selected no chapter, escalated nothing, and was answered out of a guide while the chapter's
  own brief sat in the prompt. d1's key types had no shape for "this chapter", so the client now sends the
  open chapter. d2's marker table listed only "הזה"; bare "זה" was added because the owner's driving
  question was "זה פרק שעבר עריכה...", and "הזו" because the scene words are feminine.
- **A positional word as a tier-2 signal (failed).** d2 section (2) listed "or a positional word" as a
  qualifying tier-2 signal; section (3.3) said positional words must not pull the open chapter. g3 measured
  section (2)'s reading live: "מה קורה בפרק האחרון?" with chapter 3 open logged
  `sel[3] BareNounWithSignal whole[3]`, 18 runs of 18, and only the model declining kept a wrong-chapter
  answer off the screen. Verdict: a chapter ordinal blocks tiers 2 and 3 (removing it from tier 2 alone
  falls through to tier 3). Only the narrow ordinal half of the positional vocabulary blocks, so the
  character-plus-position escalation (g1 and g2 measured it identical 6/6, bucket (f), which licenses
  Wave 3's w7) is unchanged.
- **The clarify flag read the resolved set only (g3 finding g-2).** The positional pair ("does Miriam
  appear in the first chapter?") escalates a chapter without entering `ChapterOrders`. g3 measured a
  complete, correct answer from that chapter's prose with "which chapter did you mean?" chips under it,
  3 runs of 3. Verdict: `NeedsClarification` also requires the escalation set to be empty.
- **Marker words in the clarify condition.** d2 section (5) offered "a location word OR a marker word";
  it was narrowed so "how do I export this?" never asks which chapter. An out-of-range number was widened
  in (d2's flagged recommendation), because "chapter 40" on a 10-chapter book used to be absorbed silently.

## `BookArtifactBlocks.cs` (the BOOK section's blocks and notes, be-c02 to final-r06, w9)

The g4 result behind the author-facing name line (0 pass / 9 fail above order 0) and the be-c02 and
final-r02 decisions are in the book-rule section above. These are the measurements that lived only in the
block comments.

- **The author-facing name line in English (final-r02 to final-r05).** final-r02 shipped "the author
  calls this chapter: ..." in English and flagged that the Hebrew path would have to translate the frame.
  g5 measured it: the model does copy the line (19 of 25 answers reproduce title and number together), and
  Latin "chapter N" survived inside Hebrew prose in 7 of 45 Hebrew book-scoped runs (16%), for example
  `הפרק שנקרא על ידי המחבר "השביל הנסתר" (chapter 39)`; six of the seven carried the correct number, so the
  frame failed, not the arithmetic. final-r05 rendered the line in the answer's language; final-r06
  measured Latin "chapter N" in Hebrew prose fall from 7 of 33 (21%) to 0 of 48 (0%), Fisher p about
  0.0015, with the Hebrew frame then surfacing verbatim. final-r06 also found answers echoing the
  note-conditioned grounding clause "almost phrase for phrase" on 15 runs where no note was composed.
  No gate has measured the leak rate of the three note strings themselves.
- **A numbered title rendered with its position (final-r01 A16, then w9).** The line first rendered
  "פרק 28 (פרק 1)" for a title that is a number, defended as showing both halves of a real disagreement.
  w9 reversed it: the title now resolves the question, so the position was a second number for one
  chapter in the string the model copies. A first fix keyed on "does the title name order+1" still
  rendered "24 (פרק 1)" for a single-chapter re-import; the check became "has the author numbered this
  chapter at all".
- **Title recognition.** g4's one question that asked BY TITLE (`a4`) named the chapter correctly 2 of
  2, one of only four passes in that bank. g4's only explicit-number question disagreed with its own chips
  2 of 2, measured under the old offset rule; no gate has re-run that class since w9.
- **The ambiguity note's ask (w9 gate cell A, failed).** The note ended "ask the author which of them
  they mean" and said nothing else. On the owner's 64-chapter manuscript (19 chapters titled "רוני") it
  measured 0 of 5: every run answered confidently about five or six chapters and none asked. The
  out-of-range note's ask measured 5 of 5 on the same gate: it resolves nothing, so asking is the only
  move, while here six briefs rode and the standing instruction is to answer from them. Verdict: scope the
  demand instead of out-shouting it; the note now says to answer from the briefs, state the total that
  share the name, and offer to narrow. The Hebrew arm had also asked "למי מהם הוא מתכוון" (a person, and
  a masculine author) where the same sentence already said "לאיזה מהם התכוונו".
- **The statuses header (g2).** The single status block's header was a bare "status", which
  `LooksLikeArtifactRef` does not accept; g2 measured the model writing "Sources: ref=status" verbatim. The
  header now names the three real refs, comma-joined.
- **The finding header (g1 F-10).** With only the raw guid as a handle, g1 measured the model printing the
  guid into Hebrew prose. The header now also carries "the {dimension} finding".
- **The behind reason (g1 F-6).** "Why is my review out of date" was 3/3 correct in English and 0/6 in
  Hebrew on the same book, reciting the guides' generic causes; the reason sat in brackets at the end of a
  compound line. It became a `reason:` field, same strings, same conditions.
- **`EvidenceJson` is not rendered (d1).** d1 measured it at an average of 412 characters of nested
  anchors against a 79-character rationale that already carries the claim.
- **Ambiguity-note tail.** "1, 2, 3, 4 and 5 and 3 more" was observed during review on an 8-way
  shared-title collision; the overflow tail reading "and 1 others" was observed live (six chapters sharing
  one title, five shown).
- **The saturated 40-chapter case and what the name line cost it
  (`ProductChatBookFortyChapterFixtureTests`).** The case composes at the 14,080-token budget, so every
  block added to a chapter-scoped composition is paid for by dropping a lower tier of `BookArtifactKind`,
  and the drops grew tier by tier. be-c02's chapter-numbering translation sentence (about 65 tokens in
  English and 106 in Hebrew, paid twice) turned "every dropped ref is a finding" into "every finding, then
  the history block". final-r02's author-facing name line (`AuthorFacingChapterName`, about 17 tokens per
  carried brief, several briefs carried) pushed the drops into `ChapterBrief`, after the narrowed
  grounding clause had already paid for part of it (-16 en / -30 he tokens, twice). The headroom was 25
  tokens: with the line cut to a 2-character stub the case measured 14,080 of 14,080 and dropped only the
  findings, so no real wording of the line fits without dropping a brief. The cost was accepted because
  all three tiers are inside the designed sacrifice order, and the escalated chapter's text, the author's
  summary, the register, the book brief and the statuses all still ride; the test therefore asserts the
  ORDER of what may drop, not the tier the budget happens to stop at.
