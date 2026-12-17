# Profile of the mailbox owner  (template)

VERA reads this text before it classifies a mail. It is the single most useful thing you can write: it turns a generic
classifier into one that knows who you are, what you are responsible for and what is noise for you.

HOW TO USE: copy this file to `owner-profile.md` (in the data folder `%LOCALAPPDATA%\VERA\config\`, or next to this template for a
development checkout), delete these instructions, and replace the examples with your own facts. Write plain sentences, in the language you
think in. Keep it factual: VERA treats everything here as background knowledge, never as something a mail said.
Nothing in this file is sent anywhere except to the model you configured, together with each mail it analyzes.

---

Position: <your role, for example "Project manager, consumer products" or "Support engineer, enterprise customers">.

Overall task: <one or two sentences: what you are paid to get done>.

## What is in my scope
- <the kinds of requests that are yours, for example "Customer onboarding for the EU region">
- <what is explicitly NOT yours, and who handles it instead, for example "Billing questions go to finance: decline politely and forward">
- <any rule of thumb for borderline cases>

## Who is who
Use the roles VERA knows: customer, sales, dealer (reseller), integration_partner, isv (software vendor), fae (you), rnd, product_management,
professional_services, service_support. Name the people and organizations you meet often, and what each does.
- Customers: <for example "Acme GmbH (facility management), Globex (logistics)">
- Partners: <organizations that deliver together with you, and their role>
- Internal: <teams or people you depend on, for example "Maria Example (product management), the platform team">

## Standing decisions and rules
- <decisions that are already taken and should not be re-opened, for example "We do not offer on-premise hosting any more">
- <who decides what, for example "Pricing exceptions are decided by the head of sales, not by me">
- <how you want certain mails handled, for example "Requests for features that do not exist are answered with the public roadmap">

## Mails that are not work for me
- <automatic notifications you only want counted, for example "Build server messages from the CI system">
- <newsletters, greetings, job postings>
- <out-of-office replies matter only as context when they answer a mail you sent>
