import { useNavigate } from "react-router";

/** Test helper: the browser's Back button, as a button the test can press. */
export function BackButton() {
  const navigate = useNavigate();
  return (
    <button type="button" onClick={() => void navigate(-1)}>
      Test back
    </button>
  );
}
