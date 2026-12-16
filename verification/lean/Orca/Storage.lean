import Std

namespace Orca.Storage

def anchor (n : Nat) := 1 + 64 * ((n - 1) / 64)

theorem anchor_bounds (n : Nat) (h : 0 < n) :
    anchor n ≤ n ∧ n < anchor n + 64 := by unfold anchor; omega

theorem groups_disjoint (m n : Nat) (h : anchor m < anchor n) :
    anchor m + 64 ≤ anchor n := by unfold anchor at *; omega

theorem anchor_fixed (n : Nat) : anchor (anchor n) = anchor n := by
  unfold anchor
  omega

/-- Logical interpretation of a shared byte range after header validation. -/
structure Delta where
  cut : Nat
  offset : Nat
  count : Nat
  literal : List UInt8

def restore (base : List UInt8) (d : Delta) : List UInt8 :=
  d.literal.take d.cut ++ (base.drop d.offset).take d.count ++ d.literal.drop d.cut

/-- Match selection is arbitrary. Only the selected bytes must agree. -/
theorem pack_roundtrip (base left middle right : List UInt8) (off : Nat)
    (matchBytes : (base.drop off).take middle.length = middle) :
    restore base ⟨left.length, off, middle.length, left ++ right⟩ = left ++ middle ++ right := by
  simp [restore, matchBytes]

structure Segment (base : List UInt8) where
  left : List UInt8
  middle : List UInt8
  right : List UInt8
  off : Nat
  valid : (base.drop off).take middle.length = middle

def pack {base} (s : Segment base) : Delta :=
  ⟨s.left.length, s.off, s.middle.length, s.left ++ s.right⟩

def bytes {base} (s : Segment base) := s.left ++ s.middle ++ s.right

theorem ordered_history (base : List UInt8) (xs : List (Segment base)) :
    (xs.map pack).map (restore base) = xs.map bytes := by
  induction xs with
  | nil => rfl
  | cons x _ ih =>
    simp only [List.map_cons, ih]
    rw [show restore base (pack x) = bytes x from pack_roundtrip _ _ _ _ _ x.valid]

theorem latest_matches_replay (base : List UInt8) (prior : List (Segment base))
    (x : Segment base) :
    (((prior ++ [x]).map pack).map (restore base)).getLast? = some (bytes x) := by
  rw [ordered_history]
  simp

def check (xs : List Int) : List Int := Id.run do
  let n :: cut :: offset :: count :: len :: bytes := xs | return [-1]
  if n < 1 || cut < 0 || offset < 0 || count < 4096 || len < 0 ||
      offset + count > len || len + cut > bytes.length then return [-1]
  let raw := bytes.map (fun i => i.toNat.toUInt8)
  let out := restore (raw.take len.toNat) ⟨cut.toNat, offset.toNat, count.toNat, raw.drop len.toNat⟩
  return (anchor n.toNat : Int) :: out.map (fun b => b.toNat)

end Orca.Storage
