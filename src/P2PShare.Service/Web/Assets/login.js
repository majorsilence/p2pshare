// The sign-in page: sends the form as JSON, and on success goes to the web interface.
// It talks only to /auth/login and holds nothing: the session is an HttpOnly cookie.
(function () {
  "use strict";

  var form = document.getElementById("login");
  var message = document.getElementById("message");
  var submit = document.getElementById("submit");

  function show(text) {
    message.textContent = text;
    message.hidden = !text;
  }

  function describeWait(seconds) {
    var minutes = Math.ceil(seconds / 60);
    return minutes <= 1 ? "a minute" : minutes + " minutes";
  }

  form.addEventListener("submit", function (event) {
    event.preventDefault();
    show("");
    submit.disabled = true;

    fetch("/auth/login", {
      method: "POST",
      credentials: "same-origin",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({
        username: form.elements.username.value,
        password: form.elements.password.value
      })
    }).then(function (response) {
      if (response.ok) {
        window.location.replace("/");
        return;
      }
      if (response.status === 429) {
        var wait = parseInt(response.headers.get("Retry-After"), 10) || 900;
        show("Too many failed attempts. Try again in " + describeWait(wait) + ".");
      } else if (response.status === 401) {
        show("Wrong user name or password.");
      } else if (response.status === 403) {
        show("The service refused this page's request. If it is behind a proxy, the proxy must pass the Host header on, port included.");
      } else {
        show("The service could not sign you in (error " + response.status + ").");
      }
      form.elements.password.value = "";
      form.elements.password.focus();
      submit.disabled = false;
    }).catch(function () {
      show("Can't reach the service.");
      submit.disabled = false;
    });
  });
})();
