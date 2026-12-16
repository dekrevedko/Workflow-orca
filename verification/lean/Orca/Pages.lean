import Std

namespace Orca.Pages

abbrev Snapshot := Nat → Option Nat

def read (lookup : Snapshot) (ids : List Nat) :=
  ids.filterMap fun id => (lookup id).map (fun v => (id, v))

theorem stable_page (one batch : Snapshot) (ids : List Nat)
    (same : ∀ i ∈ ids, batch i = one i) : read batch ids = read one ids := by
  induction ids with
  | nil => rfl
  | cons a xs ih =>
    simp only [read, List.filterMap_cons, same a (by simp)]
    specialize ih (fun i h => same i (by simp [h]))
    unfold read at ih
    rw [ih]

theorem split_pages (one : Snapshot) (pages : List (List Nat)) :
    pages.flatMap (read one) = read one pages.flatten := by
  induction pages with
  | nil => rfl
  | cons p ps ih =>
    rw [List.flatMap_cons, ih]
    simp [read]

theorem bound_to_owner (one : Snapshot) (ids : List Nat) (i v : Nat)
    (h : (i,v) ∈ read one ids) : i ∈ ids ∧ one i = some v := by
  simp [read, List.mem_filterMap] at h
  exact h

end Orca.Pages
