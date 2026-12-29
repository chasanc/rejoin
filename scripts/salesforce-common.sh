# Shared by seed-salesforce and change-salesforce. Sourced, not run.
# Prints counts only, never record IDs or the org address.

org=${1:-rejoin}
types=('Security Auditor' 'Risk Analyst' 'Governance Lead')

# CSV files with record IDs live here and nowhere else.
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT

fail() { echo "${0##*/}: $*" >&2; exit 1; }

# Our records are the members Sample-001 to Sample-250 and their certifications. Every query names them all.
names=$(printf "'Sample-%03d'," $(seq 250)); names=${names%,}

query() {  # SOQL, jq list of the columns
  sf data query -o "$org" --json -q "$1" > "$tmp/query.json" 2> /dev/null || fail "cannot query the org '$org'"
  jq -r ".result.records[] | $2 | @tsv" "$tmp/query.json"
}

# members.tsv: ID, last name. certs.tsv: ID, member ID, type.
read_ours() {
  query "SELECT Id, LastName FROM Contact WHERE LastName IN ($names)" '[.Id, .LastName]' > "$tmp/members.tsv"
  query "SELECT Id, Member__c, Certificate_Type__c FROM Certification__c WHERE Member__r.LastName IN ($names)" \
    '[.Id, .Member__c, .Certificate_Type__c]' > "$tmp/certs.tsv"
  members=$(wc -l < "$tmp/members.tsv")
  certs=$(wc -l < "$tmp/certs.tsv")
  # Anything else means the org holds records that these scripts did not make.
  [[ -z $(cut -f2 "$tmp/members.tsv" | sort | uniq -d) ]] || fail "two members have the same Sample name"
  [[ -z $(cut -f2 "$tmp/certs.tsv" | sort | uniq -d) ]] || fail "a Sample member has two certifications"
}

# Every replayed event counts too, so stop well before the daily 10,000 are gone.
check_quota() {
  local left
  left=$(sf org list limits -o "$org" --json 2> /dev/null \
    | jq -r '.result[] | select(.name == "DailyDeliveredPlatformEvents") | .remaining') \
    || fail "cannot read the limits of the org '$org'"
  echo "Event quota left: $left"
  (( left >= 3000 )) || fail "less than 3,000 events left"
}

bulk() {  # import|update|delete, object, CSV file with a header line
  local rows
  rows=$(($(wc -l < "$3") - 1))
  (( rows > 0 )) || return 0
  sf data "$1" bulk -o "$org" -s "$2" -f "$3" --line-ending LF -w 10 --json > "$tmp/bulk.json" 2> /dev/null \
    || fail "$1 of $rows $2 rows failed: $(jq -r .message "$tmp/bulk.json" | sed -E 's/[A-Za-z0-9]{15,18}/<id>/g')"
  echo "$1 $2: $rows rows"
}
