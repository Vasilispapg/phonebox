# Task board (Trello)

The **Task board** widget lists the open Trello cards assigned to you by due date: overdue ones first, then today's,
then the next ones, with their board, list and labels. An **a Trello card is due** rule can show a page or a
notification while a card is due today or overdue.

It is read-only. The agent only reads; it never creates, moves, archives or comments on anything in Trello.

## Set it up

1. Open [trello.com/power-ups/admin](https://trello.com/power-ups/admin) and make a new Power-Up for one of your
   Workspaces (any name, for example *PhoneBox*; no iframe connector URL is needed).
2. Select the Power-Up, then **Authorization › Trello auth**. Press **Generate a new API key** if there is none yet, and
   copy the **API key** (32 letters and digits), not the secret.
3. Make a read-only token for your account. Open this address in your browser with your key in place of `YOUR_KEY`,
   then press **Allow** and copy the token Trello shows. This address asks for read access only; the **Token** link
   next to the key makes a token that can also change your whole Trello account, which PhoneBox does not need:

   ```
   https://trello.com/1/authorize?expiration=30days&scope=read&response_type=token&name=PhoneBox&key=YOUR_KEY
   ```

   `scope=read` gives the token read access only. `expiration` can be `1day`, `30days` or `never`; a token that
   expires has to be made again, and the widget says when Trello refuses it.
4. In **Settings › General › Trello**, turn on **Connect Trello**, paste the key and the token, and save.
5. Add a **Task board** widget (Web & data) to a page, or a rule with **a Trello card is due**.

## What it reads, and what reaches the phone

- Every 5 minutes, only while Trello is on and a Task board widget is on an enabled page or an enabled rule uses it,
  the agent makes two `GET` requests to `api.trello.com`: your open cards, and your open boards with their lists (for
  their names). One reading serves every phone.
- The key and the token go in the `Authorization` header, never in an address. They are write-only: the settings page
  never shows them again, and they never reach the phone, the log or an error message.
- The phone gets, for up to 200 cards: the card's id, title, due date, whether it is done, its board and list names and
  its labels' names and colours. Never descriptions, comments, members, attachments or links.
- After Trello refuses the key or the token, the cards are cleared and nothing is asked again until you change the key or
  the token. Turning Trello off and on again tries once more only if the agent sees it off (it looks every 5 seconds),
  so change the key or the token to be sure.
- The phone gets up to 200 cards (those due by the end of today first); the **a Trello card is due** rule looks at every
  card Trello returns, past the 200.

## Widget options

- **Boards to show**: board names (or part of them) separated by commas; empty shows every board.
- **Show cards marked done** (off by default) and **Show cards without a due date** (on by default).
- **Open cards on the PC** (off by default): a tap on a card opens it in the computer's browser. The phone sends
  the card's id and the ids of its page and widget (the agent checks that widget's own option); the agent opens the
  `trello.com` link Trello gave it for that card, and nothing else.

## The rule

**a Trello card is due** holds while a card that is not done has a due date before the end of today on the computer's
clock, overdue ones included. Its text says how many cards are due, never their titles, since a rule's text is written
to the agent's log. Its text field takes board names (or part of them) separated by `|`; empty means any
board.

## Turning it off

Turn off **Connect Trello**, clear the key or the token, or remove the widget and the rule. The previous key and token
stay in `config.json.bak` until the next save, so to retire a token, revoke it in Trello (your account's
**Settings › Applications**, or the Power-Up's admin page).
