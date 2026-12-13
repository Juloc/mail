-- Slice C: the AI's proposals (a mail to send, a draft, a group move). The proposal lives in Mail, not in the AI app (DECISIONS 4):
-- the card shows the whole mail from here, and the hash of the payload catches a changed text. A row belongs to one person (owner_id).
create table mail_proposal (
  id        uuid primary key,
  -- a person's proposals go with the person (AUTH-12)
  owner_id  uuid not null references users (id) on delete cascade,
  kind      text not null check (kind in ('send', 'draft', 'move')),
  payload   jsonb not null,
  hash      text not null,
  created   timestamptz not null default now(),
  state     text not null default 'open' check (state in ('open', 'done', 'dropped'))
);
create index mail_proposal_owner on mail_proposal (owner_id, state, created desc);
